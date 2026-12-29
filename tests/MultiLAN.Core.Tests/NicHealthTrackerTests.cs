using MultiLAN.Core.Health;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Unit tests for the NIC health state machine (VELO-15): explicit states, selection
/// eligibility, cooldown/hysteresis against flaps, removal/re-add revalidation, address
/// change revalidation, escalation caps and the optimistic cold start that keeps the
/// pre-VELO-15 default behaviour. All time is injected — fully deterministic.
/// </summary>
public class NicHealthTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static NicHealthObservation Candidate(string name, string address = "192.168.1.10", int index = 5, bool linkUp = true) => new()
    {
        NicName = name,
        IsCandidate = true,
        IsLinkUp = linkUp,
        LinkSpeedBitsPerSecond = 2_500_000_000,
        LocalAddress = address,
        InterfaceIndex = index,
    };

    private static NicHealthObservation Excluded(string name, string reason = "not up (Down)") => new()
    {
        NicName = name,
        IsCandidate = false,
        IsLinkUp = false,
        ExclusionReason = reason,
    };

    private static (NicHealthTracker tracker, ManualTimeProvider time) NewTracker(NicHealthOptions? options = null)
    {
        var time = new ManualTimeProvider(T0);
        return (new NicHealthTracker(options, time), time);
    }

    private static NicHealthRecord Record(NicHealthTracker tracker, string name)
    {
        NicHealthRecord record = Assert.Single(tracker.Snapshot(), r => r.NicName == name);
        return record;
    }

    [Fact]
    public void ColdStart_FirstSeenCandidateIsAvailable_UnknownNamesAreSelectable()
    {
        (NicHealthTracker tracker, _) = NewTracker();

        // Unknown names are optimistically selectable: a tracker that never saw a NIC
        // cannot break selection (pre-VELO-15 behaviour preserved).
        Assert.True(tracker.IsSelectable("never-seen"));

        tracker.ObserveInventory(new[] { Candidate("ether-a"), Candidate("ether-b") });

        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-b").State);
        Assert.True(tracker.IsSelectable("ether-a"));
        Assert.True(tracker.IsSelectable("ether-b"));
    }

    [Fact]
    public void ColdStart_NeverCandidateAdaptersAreNotTracked()
    {
        (NicHealthTracker tracker, _) = NewTracker();

        // Virtual/VPN adapters (never candidates) must not accumulate health records.
        tracker.ObserveInventory(new[]
        {
            Candidate("ether-a"),
            Excluded("Tailscale", "virtual/VPN adapter"),
        });

        Assert.Equal(1, tracker.TrackedCount);
        Assert.Equal("ether-a", Assert.Single(tracker.Snapshot()).NicName);
    }

    [Fact]
    public void FailureStreak_DegradesThenStopsAtThresholds()
    {
        (NicHealthTracker tracker, _) = NewTracker(); // defaults: degraded 3, stopped 5
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        for (int i = 0; i < 2; i++) tracker.RecordConnectFailure("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.Equal(2, Record(tracker, "ether-a").ConsecutiveFailures);
        Assert.True(tracker.IsSelectable("ether-a"));

        tracker.RecordConnectFailure("ether-a"); // 3rd → Degraded
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);
        Assert.False(tracker.IsSelectable("ether-a"));

        tracker.RecordConnectFailure("ether-a"); // 4th: still Degraded
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);

        tracker.RecordConnectFailure("ether-a"); // 5th → Stopped
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.False(tracker.IsSelectable("ether-a"));
    }

    // ---- Degraded is not a terminal state (PR #13 review regressions) -----------------

    [Fact]
    public void Degraded_CooldownElapsed_Revalidates_ProbeSuccessRejoins()
    {
        // Regression: a NIC with only transient connect failures (link up, inventory
        // present) was excluded from selection as Degraded forever — never retried, so
        // it could never prove itself healthy again. Degraded now carries the same
        // time-boxed return path as Stopped.
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker(); // cooldown 30s default
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        for (int i = 0; i < 3; i++) tracker.RecordConnectFailure("ether-a");
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);
        Assert.False(tracker.IsSelectable("ether-a"));
        Assert.Equal(T0 + TimeSpan.FromSeconds(30), Record(tracker, "ether-a").EarliestProbeUtc);

        // Cooldown elapsed: probe-eligible again (no inventory event needed).
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
        Assert.True(tracker.IsSelectable("ether-a"));

        // The probe (a successful connection attempt) completes the rejoin.
        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.True(tracker.IsSelectable("ether-a"));
        Assert.Equal(0, Record(tracker, "ether-a").ConsecutiveFailures);
    }

    [Fact]
    public void Degraded_FailedProbe_StopsWithEscalatedCooldown_ThenNormalRejoinCycle()
    {
        // Degraded → (cooldown) → Revalidating → probe fails → Stopped with the
        // escalated cooldown: the failure-streak path now reaches the stop/probe
        // machinery instead of dead-ending in Degraded.
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker(); // 30s, factor 2.0
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        for (int i = 0; i < 3; i++) tracker.RecordConnectFailure("ether-a");
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);

        tracker.RecordConnectFailure("ether-a"); // probe failed
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.Equal(1, Record(tracker, "ether-a").RejoinEscalation);
        Assert.Equal(T0 + TimeSpan.FromSeconds(90), Record(tracker, "ether-a").EarliestProbeUtc); // 30 + 60

        // From Stopped the regular cooldown/probe cycle continues to a full recovery.
        time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.Equal(0, Record(tracker, "ether-a").RejoinEscalation);
    }

    [Fact]
    public void Degraded_FurtherFailures_PushProbeGateBack()
    {
        // A NIC that keeps failing while degraded (e.g. through the engine's
        // all-excluded fallback) does not get to probe sooner: each failure refreshes
        // the gate (hysteresis), but the stop threshold still applies.
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        for (int i = 0; i < 3; i++) tracker.RecordConnectFailure("ether-a"); // → Degraded, gate T0+30
        time.Advance(TimeSpan.FromSeconds(10));

        tracker.RecordConnectFailure("ether-a"); // 4th failure (below stop 5): still Degraded
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);
        Assert.Equal(T0 + TimeSpan.FromSeconds(40), Record(tracker, "ether-a").EarliestProbeUtc); // refreshed

        time.Advance(TimeSpan.FromSeconds(30)); // T0+40: the refreshed gate elapses, not the old one
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
    }

    [Fact]
    public void Degraded_SuccessViaFallback_ClearsGate_FreshGateOnNextDegrade()
    {
        // A success through the all-excluded fallback rejoins the NIC and clears any
        // probe gate; a later failure streak degrades it again with a fresh (not stale,
        // already-elapsed) gate.
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        for (int i = 0; i < 3; i++) tracker.RecordConnectFailure("ether-a");
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);

        tracker.RecordConnectSuccess("ether-a"); // fallback tried it anyway — and it worked
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.Null(Record(tracker, "ether-a").EarliestProbeUtc);

        for (int i = 0; i < 3; i++) tracker.RecordConnectFailure("ether-a"); // new streak
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);
        Assert.Equal(T0 + TimeSpan.FromSeconds(30), Record(tracker, "ether-a").EarliestProbeUtc);
        Assert.False(tracker.IsSelectable("ether-a")); // no phantom instant re-probe
    }

    [Fact]
    public void Success_ResetsFailureStreakAndRejoinsFromDegradedOrStopped()
    {
        (NicHealthTracker tracker, _) = NewTracker(options: new NicHealthOptions
        {
            DegradedFailureThreshold = 2,
            StoppedFailureThreshold = 3,
        });
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        tracker.RecordConnectFailure("ether-a");
        tracker.RecordConnectFailure("ether-a");
        Assert.Equal(NicHealthState.Degraded, Record(tracker, "ether-a").State);

        tracker.RecordConnectSuccess("ether-a"); // success recovers a degraded NIC
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.Equal(0, Record(tracker, "ether-a").ConsecutiveFailures);
        Assert.True(tracker.IsSelectable("ether-a"));

        // Degraded → Stopped, then a success through the engine's all-unusable fallback
        // rejoins it directly (a successful attempt IS the rejoin health check).
        tracker.RecordConnectFailure("ether-a");
        tracker.RecordConnectFailure("ether-a");
        tracker.RecordConnectFailure("ether-a");
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);

        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.True(tracker.IsSelectable("ether-a"));
    }

    [Fact]
    public void UnknownNames_IgnoreConnectOutcomes()
    {
        (NicHealthTracker tracker, _) = NewTracker();

        tracker.RecordConnectSuccess("never-seen"); // ignored, no record created
        tracker.RecordConnectFailure("never-seen");
        Assert.Equal(0, tracker.TrackedCount);
    }

    [Fact]
    public void LinkDown_StopsNic_CooldownGatesRejoin_ThenProbeRequired()
    {
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker(); // cooldown 30s default
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        // OS reports the adapter down → it is no longer a candidate.
        tracker.ObserveInventory(new[] { Excluded("ether-a") });
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.Contains("not a candidate", Record(tracker, "ether-a").Reason, StringComparison.Ordinal);
        Assert.False(tracker.IsSelectable("ether-a"));

        // Link back up before the cooldown elapsed: flap damping keeps it stopped.
        time.Advance(TimeSpan.FromSeconds(10));
        tracker.ObserveInventory(new[] { Candidate("ether-a") });
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.False(tracker.IsSelectable("ether-a"));

        // Repeated observations must not push the cooldown back.
        time.Advance(TimeSpan.FromSeconds(10)); // T0+20
        tracker.ObserveInventory(new[] { Candidate("ether-a") });
        Assert.False(tracker.IsSelectable("ether-a"));

        // Cooldown elapsed (T0+30): rejoin candidate — selectable as a probe, not yet trusted.
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
        Assert.True(tracker.IsSelectable("ether-a"));

        // The probe (a successful connection attempt) completes the rejoin.
        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.True(tracker.IsSelectable("ether-a"));
    }

    [Fact]
    public void CandidateWithLinkDownObservation_StopsWithLinkDownReason()
    {
        (NicHealthTracker tracker, _) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        // A candidate the OS reports link-down (e.g. filter options include down adapters).
        tracker.ObserveInventory(new[] { Candidate("ether-a", linkUp: false) });

        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.Contains("link down", Record(tracker, "ether-a").Reason, StringComparison.Ordinal);
        Assert.False(tracker.IsSelectable("ether-a"));
    }

    [Theory]
    [InlineData(1.0, 10, 10, 10)]
    [InlineData(2.0, 20, 40, 45)]
    public void Stopped_RepeatedFailures_RefreshProbeDeadlineFromLatestFailure(
        double factor, int firstDelay, int secondDelay, int thirdDelay)
    {
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker(new NicHealthOptions
        {
            RejoinCooldown = TimeSpan.FromSeconds(10),
            MaxRejoinCooldown = TimeSpan.FromSeconds(45),
            FlapBackoffFactor = factor,
        });
        tracker.ObserveInventory(new[] { Candidate("ether-a") });
        tracker.ObserveInventory(new[] { Excluded("ether-a") });

        foreach (int delay in new[] { firstDelay, secondDelay, thirdDelay, thirdDelay })
        {
            time.Advance(TimeSpan.FromSeconds(1));
            tracker.RecordConnectFailure("ether-a");
            NicHealthRecord record = Record(tracker, "ether-a");
            Assert.Equal(NicHealthState.Stopped, record.State);
            Assert.Equal(time.GetUtcNow() + TimeSpan.FromSeconds(delay), record.EarliestProbeUtc);
        }
    }

    [Fact]
    public void ProbeFailure_EscalatesCooldown_GeometricallyUpToTheCap()
    {
        var time = new ManualTimeProvider(T0);
        var tracker = new NicHealthTracker(new NicHealthOptions
        {
            RejoinCooldown = TimeSpan.FromSeconds(30),
            MaxRejoinCooldown = TimeSpan.FromMinutes(4),
            FlapBackoffFactor = 2.0,
        }, time);
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        // Stop 1 (base cooldown 30s), failed probe → stop 2 at 60s, failed → 120s, ... capped at 4min.
        tracker.ObserveInventory(new[] { Excluded("ether-a") });
        Assert.Equal(T0 + TimeSpan.FromSeconds(30), Record(tracker, "ether-a").EarliestProbeUtc);

        time.Set(T0 + TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
        tracker.RecordConnectFailure("ether-a"); // probe failed
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.Equal(1, Record(tracker, "ether-a").RejoinEscalation);
        Assert.Equal(T0 + TimeSpan.FromSeconds(90), Record(tracker, "ether-a").EarliestProbeUtc); // 30 + 60

        time.Set(T0 + TimeSpan.FromSeconds(90));
        tracker.RecordConnectFailure("ether-a"); // second probe failed
        Assert.Equal(2, Record(tracker, "ether-a").RejoinEscalation);
        Assert.Equal(T0 + TimeSpan.FromSeconds(210), Record(tracker, "ether-a").EarliestProbeUtc); // 90 + 120

        time.Set(T0 + TimeSpan.FromSeconds(210));
        tracker.RecordConnectFailure("ether-a"); // third probe failed
        Assert.Equal(3, Record(tracker, "ether-a").RejoinEscalation);
        // 30s × 2³ = 240s = the 4min cap exactly: earliest probe = T0+210s+240s = T0+450s.
        Assert.Equal(T0 + TimeSpan.FromSeconds(450), Record(tracker, "ether-a").EarliestProbeUtc);

        // The cap holds: further escalations never exceed MaxRejoinCooldown — after it the
        // NIC is probe-eligible again.
        time.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);

        // A successful probe rejoins and resets the escalation.
        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
        Assert.Equal(0, Record(tracker, "ether-a").RejoinEscalation);
    }

    [Fact]
    public void Removal_StopsNic_ReadditionRequiresCooldownThenProbe()
    {
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a"), Candidate("ether-b") });

        // ether-a disappears from the inventory (unplugged).
        tracker.ObserveInventory(new[] { Candidate("ether-b") });
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.Contains("removed", Record(tracker, "ether-a").Reason, StringComparison.Ordinal);
        Assert.False(tracker.IsSelectable("ether-a"));

        // Re-plugged before the cooldown: still stopped (no immediate rejoin on a short flap).
        time.Advance(TimeSpan.FromSeconds(5));
        tracker.ObserveInventory(new[] { Candidate("ether-a"), Candidate("ether-b") });
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.False(tracker.IsSelectable("ether-a"));

        // Cooldown elapsed: probe-eligible, and a successful attempt rejoins it.
        time.Advance(TimeSpan.FromSeconds(25));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);
    }

    [Fact]
    public void FailedProbeOnReaddedNic_EscalatesCooldown()
    {
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a") });

        tracker.ObserveInventory(Array.Empty<NicHealthObservation>()); // removed
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);

        tracker.RecordConnectFailure("ether-a"); // pulled back / probe failed before proving itself
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.Equal(1, Record(tracker, "ether-a").RejoinEscalation);
        Assert.Equal(T0 + TimeSpan.FromSeconds(90), Record(tracker, "ether-a").EarliestProbeUtc); // 30 base + 60 escalated
    }

    [Fact]
    public void AddressChange_InvalidatesBinding_ImmediateRevalidation()
    {
        (NicHealthTracker tracker, _) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a", address: "192.168.1.10", index: 5) });
        Assert.True(tracker.IsSelectable("ether-a"));

        // DHCP moved the NIC to a new address: the old binding is invalid, the NIC must
        // revalidate through a connection attempt (no cooldown wait — the change itself
        // is the trigger).
        tracker.ObserveInventory(new[] { Candidate("ether-a", address: "192.168.1.99", index: 5) });
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
        Assert.True(tracker.IsSelectable("ether-a"));

        tracker.RecordConnectSuccess("ether-a");
        Assert.Equal(NicHealthState.Available, Record(tracker, "ether-a").State);

        // Interface index change alone also forces revalidation.
        tracker.ObserveInventory(new[] { Candidate("ether-a", address: "192.168.1.99", index: 6) });
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
    }

    [Fact]
    public void InterfaceIndexChanged_WhileStopped_DoesNotBypassCooldown()
    {
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a", index: 5) });

        tracker.ObserveInventory(new[] { Excluded("ether-a") }); // link down → stopped
        time.Advance(TimeSpan.FromSeconds(10));

        // Same NIC, still down, different ifIndex reported: no revalidation bypass.
        tracker.ObserveInventory(new[] { Excluded("ether-a", "not up (Down)") });
        Assert.Equal(NicHealthState.Stopped, Record(tracker, "ether-a").State);
        Assert.False(tracker.IsSelectable("ether-a"));

        time.Advance(TimeSpan.FromSeconds(20)); // cooldown elapses at T0+30
        Assert.Equal(NicHealthState.Revalidating, Record(tracker, "ether-a").State);
    }

    [Fact]
    public void AllNicsUnhealthy_NoneSelectable_CallerFallsBack()
    {
        (NicHealthTracker tracker, _) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a"), Candidate("ether-b") });

        tracker.ObserveInventory(new[] { Excluded("ether-a"), Excluded("ether-b") });

        Assert.False(tracker.IsSelectable("ether-a"));
        Assert.False(tracker.IsSelectable("ether-b"));
        // The tracker only reports eligibility; the engine's deterministic fallback keeps
        // connections flowing (covered in HealthEngineTests.AllNicsExcluded_...).
    }

    [Fact]
    public void EmptyObservation_MarksEveryTrackedNicRemoved()
    {
        (NicHealthTracker tracker, _) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-a"), Candidate("ether-b") });

        tracker.ObserveInventory(Array.Empty<NicHealthObservation>());

        Assert.All(tracker.Snapshot(), r => Assert.Equal(NicHealthState.Stopped, r.State));
        Assert.All(tracker.Snapshot(), r => Assert.Contains("removed", r.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public void Snapshot_IsStableInInsertionOrder_AndCarriesDiagnostics()
    {
        (NicHealthTracker tracker, ManualTimeProvider time) = NewTracker();
        tracker.ObserveInventory(new[] { Candidate("ether-b"), Candidate("ether-a") });

        IReadOnlyList<NicHealthRecord> snapshot = tracker.Snapshot();
        Assert.Equal(new[] { "ether-b", "ether-a" }, snapshot.Select(r => r.NicName)); // first-seen order

        tracker.RecordConnectFailure("ether-a");
        NicHealthRecord record = Record(tracker, "ether-a");
        Assert.Equal(T0, record.LastChangedUtc);
        Assert.Equal(1, record.ConsecutiveFailures);
        Assert.Null(record.EarliestProbeUtc); // only Stopped NICs expose a probe gate
        Assert.Equal("first observed", Record(tracker, "ether-b").Reason); // never changed

        // No sensitive data: the record is identity + state + counters + timestamps only.
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(T0, record.LastChangedUtc);
    }

    [Fact]
    public void Options_RejectInvalidValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions { DegradedFailureThreshold = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions { StoppedFailureThreshold = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions
        {
            DegradedFailureThreshold = 5,
            StoppedFailureThreshold = 3, // stopped below degraded: non-monotonic
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions { RejoinCooldown = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions
        {
            RejoinCooldown = TimeSpan.FromMinutes(1),
            MaxRejoinCooldown = TimeSpan.FromSeconds(30), // max below base
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions { FlapBackoffFactor = 0.5 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions { FlapBackoffFactor = double.NaN }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NicHealthTracker(new NicHealthOptions { FlapBackoffFactor = double.PositiveInfinity }));
    }

    [Fact]
    public void NullArguments_AreRejected()
    {
        (NicHealthTracker tracker, _) = NewTracker();
        Assert.Throws<ArgumentNullException>(() => tracker.IsSelectable(null!));
        Assert.Throws<ArgumentNullException>(() => tracker.RecordConnectSuccess(null!));
        Assert.Throws<ArgumentNullException>(() => tracker.RecordConnectFailure(null!));
        Assert.Throws<ArgumentNullException>(() => tracker.ObserveInventory(null!));
    }

    [Fact]
    public void ConcurrentUse_StaysConsistent()
    {
        (NicHealthTracker tracker, _) = NewTracker();
        var names = new[] { "ether-a", "ether-b", "ether-c" };
        tracker.ObserveInventory(names.Select(n => Candidate(n)).ToList());

        Parallel.For(0, 200, i =>
        {
            if (i % 3 == 0) tracker.RecordConnectFailure(names[i % names.Length]);
            else if (i % 3 == 1) tracker.RecordConnectSuccess(names[i % names.Length]);
            else tracker.IsSelectable(names[i % names.Length]);
        });
        tracker.ObserveInventory(names.Select(n => Excluded(n)).ToList());

        // Every NIC ends stopped after the exclusion observation; no torn state.
        Assert.All(tracker.Snapshot(), r =>
        {
            Assert.Equal(NicHealthState.Stopped, r.State);
            Assert.True(r.LastChangedUtc >= T0);
        });
        Assert.Equal(3, tracker.TrackedCount);
    }
}
