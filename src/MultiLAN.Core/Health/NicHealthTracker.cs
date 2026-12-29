namespace MultiLAN.Core.Health;

/// <summary>
/// Per-NIC health state machine (VELO-15, docs/adr/0008). It turns the periodic inventory
/// refresh (diffs, link state, address/identifier changes) plus connect outcomes into an
/// explicit state per NIC — <see cref="NicHealthState.Available"/> /
/// <see cref="NicHealthState.Degraded"/> / <see cref="NicHealthState.Stopped"/> /
/// <see cref="NicHealthState.Revalidating"/> — and answers "may this NIC receive a new
/// connection?".
///
/// Design constraints from the issue and ADR 0008:
/// <list type="bullet">
/// <item><b>New connections only.</b> The tracker has no handle on live connections; state
///   changes never migrate established connections, they only shape selection of new ones
///   (the engine applies the eligible set; ADR 0003 pinning is inherited).</item>
/// <item><b>Rejoin requires proof.</b> A non-selectable NIC — stopped (link down, removed,
///   stop-threshold failures) or degraded (degrade-threshold failures) — waits out a
///   cooldown, then enters <see cref="NicHealthState.Revalidating"/>: new connection
///   attempts double as the rejoin health check. A success rejoins it as
///   <see cref="NicHealthState.Available"/>; a failure stops it again with an escalated
///   cooldown (flap damping — short flaps cannot rejoin immediately). Neither state is a
///   dead end: a NIC with only transient connect failures probes its way back in.</item>
/// <item><b>Optimistic cold start.</b> First-seen candidates start <see cref="NicHealthState.Available"/>
///   and unknown names are selectable, so a tracker without observations behaves exactly
///   like no health management at all (default behaviour preserved).</item>
/// <item><b>No starvation.</b> The tracker only reports eligibility; when every NIC is
///   ineligible the caller (the engine) falls back deterministically to the full set, and
///   failed detection simply produces no observations (previous state is kept — nothing
///   is fabricated).</item>
/// <item><b>No sensitive data.</b> Inputs and records carry NIC identity, link facts,
///   counters and timestamps only — never credentials, TLS plaintext or payload content.</item>
/// <item><b>Deterministic and testable.</b> All time comes from an injected
///   <see cref="TimeProvider"/>; there is no event-subscription requirement — the service
///   drives it from its existing periodic re-detection.</item>
/// </list>
///
/// Thread-safe: every public method is guarded by a single lock; the work under it is
/// bounded by the NIC count.
/// </summary>
public sealed class NicHealthTracker
{
    private readonly NicHealthOptions _opt;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _nics = new(StringComparer.Ordinal);
    private readonly List<string> _order = new(); // insertion order: stable snapshots

    public NicHealthTracker(NicHealthOptions? options = null, TimeProvider? timeProvider = null)
    {
        _opt = (options ?? new NicHealthOptions()).Validate();
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// True when <paramref name="nicName"/> may receive a new connection attempt.
    /// <see cref="NicHealthState.Available"/> and a cooldown-elapsed
    /// <see cref="NicHealthState.Revalidating"/> (probe) NIC are eligible;
    /// <see cref="NicHealthState.Degraded"/> and <see cref="NicHealthState.Stopped"/> are
    /// not. Unknown names are eligible (optimistic — the tracker only excludes NICs it has
    /// observed unhealthy), so a tracker that never saw a NIC cannot break its selection.
    /// </summary>
    public bool IsSelectable(string nicName)
    {
        ArgumentNullException.ThrowIfNull(nicName);
        lock (_lock)
        {
            MaterializeCooldownsLocked();
            return !_nics.TryGetValue(nicName, out Entry? entry) || entry.State is NicHealthState.Available or NicHealthState.Revalidating;
        }
    }

    /// <summary>
    /// Records a successful connect attempt on <paramref name="nicName"/>: resets the
    /// failure streak and — from <see cref="NicHealthState.Revalidating"/> or
    /// <see cref="NicHealthState.Stopped"/> (reached through the engine's all-unusable
    /// fallback) — rejoins the NIC as <see cref="NicHealthState.Available"/> and resets the
    /// cooldown escalation. Unknown names are ignored (defensive).
    /// </summary>
    public void RecordConnectSuccess(string nicName)
    {
        ArgumentNullException.ThrowIfNull(nicName);
        lock (_lock)
        {
            if (!_nics.TryGetValue(nicName, out Entry? entry)) return;
            entry.ConsecutiveFailures = 0;
            if (entry.State is not NicHealthState.Available)
                TransitionLocked(entry, NicHealthState.Available, "rejoined after a successful connection");
            entry.RejoinEscalation = 0;
            entry.EarliestProbeUtc = null; // clean rejoin: no stale gate can phantom a future probe
        }
    }

    /// <summary>
    /// Records a failed connect attempt on <paramref name="nicName"/>: accrues the
    /// consecutive-failure streak (Available → Degraded → Stopped at the configured
    /// thresholds) or, for a probing <see cref="NicHealthState.Revalidating"/> NIC, stops it
    /// again with an escalated cooldown. Unknown names are ignored (defensive).
    /// </summary>
    public void RecordConnectFailure(string nicName)
    {
        ArgumentNullException.ThrowIfNull(nicName);
        lock (_lock)
        {
            MaterializeCooldownsLocked();
            if (!_nics.TryGetValue(nicName, out Entry? entry)) return;

            switch (entry.State)
            {
                case NicHealthState.Revalidating:
                    // Failed probe: back to quarantine, cooldown escalated (flap damping).
                    entry.RejoinEscalation = Escalate(entry.RejoinEscalation);
                    EnterStoppedLocked(entry, "rejoin probe failed; cooling down before the next probe");
                    break;

                case NicHealthState.Stopped:
                    // Still bad while the engine's fallback kept trying it: escalate and
                    // push the next probe back (hysteresis against a persistently bad NIC).
                    entry.RejoinEscalation = Escalate(entry.RejoinEscalation);
                    EnterStoppedLocked(entry, "still failing; cooldown extended");
                    break;

                default: // Available or Degraded
                    entry.ConsecutiveFailures++;
                    if (entry.ConsecutiveFailures >= _opt.StoppedFailureThreshold)
                        EnterStoppedLocked(entry, $"connect failure threshold reached ({entry.ConsecutiveFailures} consecutive)");
                    else if (entry.ConsecutiveFailures >= _opt.DegradedFailureThreshold)
                    {
                        if (entry.State is not NicHealthState.Degraded)
                            TransitionLocked(entry, NicHealthState.Degraded,
                                $"degraded ({entry.ConsecutiveFailures} consecutive connect failures)");
                        // Degraded is NOT a terminal state: it gets the same time-boxed
                        // return path as Stopped (PR #13 review fix). Without this gate a
                        // degraded NIC is excluded from selection, never retried, its
                        // failure streak freezes and the stop/probe machinery is dead —
                        // a NIC with only transient failures would stay excluded forever.
                        // The gate refreshes on each further failure (hysteresis): a NIC
                        // that keeps failing does not probe sooner.
                        entry.EarliestProbeUtc = _time.GetUtcNow() + CooldownFor(entry.RejoinEscalation);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// Applies one inventory refresh: diffs the observed NIC set against the tracked one
    /// (removed NICs stop), reacts to link-state changes (down stops, up needs the cooldown
    /// to elapse before probing) and to address/identifier changes (old binding invalid →
    /// immediate revalidation). Adapters that were never candidates and are not candidates
    /// now (virtual/VPN/etc.) are ignored — the tracker only manages usable NICs.
    /// Repeated identical observations are idempotent and never push a cooldown back.
    /// </summary>
    public void ObserveInventory(IReadOnlyList<NicHealthObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(observations);
        lock (_lock)
        {
            MaterializeCooldownsLocked();
            DateTimeOffset now = _time.GetUtcNow();

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (NicHealthObservation obs in observations)
            {
                ArgumentNullException.ThrowIfNull(obs);
                if (string.IsNullOrWhiteSpace(obs.NicName)) continue;
                seen.Add(obs.NicName);

                if (!_nics.TryGetValue(obs.NicName, out Entry? entry))
                {
                    // Never-tracked adapters only matter while they are candidates; a
                    // candidate's first sighting is the optimistic cold start.
                    if (obs.IsCandidate)
                        AddLocked(obs, now);
                    continue;
                }

                bool addressChanged = entry.HasAddress
                    && (!string.Equals(entry.Address, obs.LocalAddress, StringComparison.Ordinal)
                        || entry.InterfaceIndex != obs.InterfaceIndex);

                if (!obs.IsCandidate)
                {
                    // Candidate → excluded (link down per the filter, or otherwise excluded).
                    if (entry.State is not NicHealthState.Stopped)
                    {
                        if (entry.State is NicHealthState.Revalidating)
                            entry.RejoinEscalation = Escalate(entry.RejoinEscalation); // flapped before proving itself
                        EnterStoppedLocked(entry, StopReason(obs, "not a candidate (link down or excluded)"));
                    }
                    entry.HasAddress = false; // binding identity is no longer valid
                    continue;
                }

                if (!obs.IsLinkUp)
                {
                    if (entry.State is not NicHealthState.Stopped)
                    {
                        if (entry.State is NicHealthState.Revalidating)
                            entry.RejoinEscalation = Escalate(entry.RejoinEscalation);
                        EnterStoppedLocked(entry, StopReason(obs, "link down"));
                    }
                    entry.HasAddress = false;
                    continue;
                }

                // Candidate and link up: record the current binding identity first, so a
                // later observation compares against the latest known address/ifIndex.
                entry.HasAddress = true;
                entry.Address = obs.LocalAddress;
                entry.InterfaceIndex = obs.InterfaceIndex;

                if (addressChanged)
                {
                    // Address/ifIndex change invalidates the old binding: treat as a re-add
                    // that must revalidate (a new connection attempt is the health check).
                    entry.ConsecutiveFailures = 0;
                    TransitionLocked(entry, NicHealthState.Revalidating,
                        "address/interface changed; revalidation required");
                    entry.EarliestProbeUtc = null; // immediately probe-eligible
                    continue;
                }

                // Stopped: the cooldown gate (materialized above) decides — repeated
                // observations must not extend the wait. Revalidating: stays probe-eligible
                // until a connect outcome decides. Available/Degraded: link up changes
                // nothing here (failure signals come from connect outcomes).
                if (entry.State is NicHealthState.Revalidating)
                    entry.EarliestProbeUtc = null;
            }

            // Tracked NICs absent from the refresh were removed from the machine.
            foreach (string name in _order)
            {
                if (seen.Contains(name)) continue;
                if (!_nics.TryGetValue(name, out Entry? entry)) continue;
                if (entry.State is NicHealthState.Stopped) continue; // already stopped
                if (entry.State is NicHealthState.Revalidating)
                    entry.RejoinEscalation = Escalate(entry.RejoinEscalation); // pulled before proving itself
                EnterStoppedLocked(entry, "removed from the inventory");
                entry.HasAddress = false;
            }
        }
    }

    /// <summary>
    /// Diagnostic snapshot of every tracked NIC in first-seen order (stable for IPC and
    /// tests). Materializes elapsed cooldowns first, so a stopped NIC whose probe window
    /// opened is reported as <see cref="NicHealthState.Revalidating"/>.
    /// </summary>
    public IReadOnlyList<NicHealthRecord> Snapshot()
    {
        lock (_lock)
        {
            MaterializeCooldownsLocked();
            var result = new List<NicHealthRecord>(_order.Count);
            foreach (string name in _order)
            {
                if (!_nics.TryGetValue(name, out Entry? entry)) continue;
                result.Add(new NicHealthRecord
                {
                    NicName = entry.Name,
                    State = entry.State,
                    Reason = entry.Reason,
                    ConsecutiveFailures = entry.ConsecutiveFailures,
                    LastChangedUtc = entry.LastChangedUtc,
                    // Both non-selectable states expose their probe gate (when the NIC
                    // may become probe-eligible again); other states have none.
                    EarliestProbeUtc = entry.State is NicHealthState.Stopped or NicHealthState.Degraded
                        ? entry.EarliestProbeUtc
                        : null,
                    RejoinEscalation = entry.RejoinEscalation,
                });
            }
            return result;
        }
    }

    /// <summary>Number of tracked NICs (diagnostics/tests).</summary>
    public int TrackedCount
    {
        get { lock (_lock) return _nics.Count; }
    }

    // --- transitions -------------------------------------------------------------

    private void AddLocked(NicHealthObservation obs, DateTimeOffset now)
    {
        _nics[obs.NicName] = new Entry
        {
            Name = obs.NicName,
            LastChangedUtc = now,
            // Record the first-seen binding identity so a later address/ifIndex change
            // is detected as a change (not treated as the first sighting).
            HasAddress = true,
            Address = obs.LocalAddress,
            InterfaceIndex = obs.InterfaceIndex,
        };
        _order.Add(obs.NicName);
    }

    private void TransitionLocked(Entry entry, NicHealthState state, string reason)
    {
        entry.State = state;
        entry.Reason = reason;
        entry.LastChangedUtc = _time.GetUtcNow();
    }

    private void EnterStoppedLocked(Entry entry, string reason)
    {
        entry.ConsecutiveFailures = 0;
        entry.EarliestProbeUtc = _time.GetUtcNow() + CooldownFor(entry.RejoinEscalation);
        TransitionLocked(entry, NicHealthState.Stopped, reason);
    }

    private int Escalate(int current) => current + 1;

    /// <summary>Base cooldown escalated <see cref="NicHealthOptions.FlapBackoffFactor"/> per step, capped.</summary>
    private TimeSpan CooldownFor(int escalation)
    {
        if (_opt.FlapBackoffFactor == 1.0) return _opt.RejoinCooldown;

        double cooldown = _opt.RejoinCooldown.TotalMilliseconds;
        double max = _opt.MaxRejoinCooldown.TotalMilliseconds;
        for (int i = 0; i < escalation; i++)
        {
            cooldown *= _opt.FlapBackoffFactor;
            if (cooldown >= max) return _opt.MaxRejoinCooldown;
        }
        return TimeSpan.FromMilliseconds(Math.Min(cooldown, max));
    }

    /// <summary>
    /// Moves Stopped and Degraded NICs whose cooldown elapsed into Revalidating
    /// (probe-eligible) — both non-selectable states carry a time-boxed return path, so
    /// neither can become a permanent exclusion. Called at the top of every public method
    /// so state materializes lazily without a timer — no background thread, no event
    /// subscription, deterministic under an injected clock.
    /// </summary>
    private void MaterializeCooldownsLocked()
    {
        DateTimeOffset now = _time.GetUtcNow();
        foreach (string name in _order)
        {
            if (!_nics.TryGetValue(name, out Entry? entry)) continue;
            if (entry.State is not (NicHealthState.Stopped or NicHealthState.Degraded)) continue;
            if (entry.EarliestProbeUtc is { } earliest && now < earliest) continue;
            entry.ConsecutiveFailures = 0;
            TransitionLocked(entry, NicHealthState.Revalidating, "cooldown elapsed; rejoin requires a successful probe");
        }
    }

    private static string StopReason(NicHealthObservation obs, string fallback) =>
        string.IsNullOrWhiteSpace(obs.ExclusionReason) ? fallback : $"{fallback} ({obs.ExclusionReason})";

    private sealed class Entry
    {
        public required string Name { get; init; }
        public NicHealthState State { get; set; } = NicHealthState.Available;
        public string Reason { get; set; } = "first observed";
        public DateTimeOffset LastChangedUtc { get; set; } = default;
        public int ConsecutiveFailures { get; set; }
        public DateTimeOffset? EarliestProbeUtc { get; set; }
        public int RejoinEscalation { get; set; }
        public bool HasAddress { get; set; }
        public string Address { get; set; } = string.Empty;
        public int InterfaceIndex { get; set; }
    }
}
