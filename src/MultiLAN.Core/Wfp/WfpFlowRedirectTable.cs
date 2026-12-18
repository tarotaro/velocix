using System.Collections.Concurrent;

namespace MultiLAN.Core.Wfp;

/// <summary>The original destination of a redirected flow, retained for the local proxy to consume.</summary>
public sealed record WfpOriginalDestination
{
    public required string Address { get; init; }
    public required int Port { get; init; }
}

/// <summary>Immutable configuration of <see cref="WfpFlowRedirectTable"/>.</summary>
public sealed record WfpFlowRedirectTableOptions
{
    /// <summary>
    /// Maximum number of live redirect records. A bounded table is a safety property, not a tuning
    /// knob: an unbounded map would let a flood of short-lived flows grow service memory without
    /// limit. When full, the oldest record is evicted so the newest flow is still retained.
    /// </summary>
    public int Capacity { get; init; } = 8192;

    /// <summary>
    /// How long a record is resolvable after it is registered. The proxy accepts the redirected
    /// connection within milliseconds, so a short TTL is enough; a stale record simply fails to
    /// resolve (fail open) rather than redirecting a later, unrelated flow that reused the tuple.
    /// </summary>
    public TimeSpan Ttl { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Thread-safe retention of each redirected flow's original destination, keyed by <see cref="WfpFlowKey"/>.
/// </summary>
/// <remarks>
/// This models the service-side half of the ADR 0012 retention requirement — "the kernel preserves the
/// original destination; the proxy consumes it rather than receiving a substituted endpoint" — as pure,
/// cross-platform logic with no WFP dependency. Every lookup is fail-open: an unknown, expired, or
/// evicted key resolves to <c>null</c>, which the proxy treats as "no redirect in effect, use normal
/// Windows routing" rather than guessing a destination. It registers no filters and opens no sockets.
/// </remarks>
public sealed class WfpFlowRedirectTable
{
    private readonly WfpFlowRedirectTableOptions _options;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<WfpFlowKey, Entry> _entries = new();
    private readonly object _evictionLock = new();

    public WfpFlowRedirectTable(WfpFlowRedirectTableOptions? options = null, TimeProvider? timeProvider = null)
    {
        _options = options ?? new WfpFlowRedirectTableOptions();
        if (_options.Capacity < 1) throw new ArgumentOutOfRangeException(nameof(options), "Capacity must be >= 1.");
        if (_options.Ttl <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options), "Ttl must be positive.");
        _time = timeProvider ?? TimeProvider.System;
    }

    public int Count => _entries.Count;

    /// <summary>
    /// Records (or refreshes) the original destination for a redirected flow, together with the
    /// <paramref name="flowId"/> issued to the driver for this flow. The flow id lets the service
    /// correlate the driver's later response to the request it answered (see
    /// <see cref="GetFlowId"/>): a response carrying a different id must not be allowed to affect
    /// this record.
    /// </summary>
    public void Register(WfpFlowKey key, Guid flowId, WfpOriginalDestination destination)
    {
        ArgumentNullException.ThrowIfNull(destination);
        DateTimeOffset now = _time.GetUtcNow();
        _entries[key] = new Entry(flowId, destination, now);

        if (_entries.Count > _options.Capacity)
            EvictDownToCapacity(now);
    }

    /// <summary>
    /// The driver flow id retained for a flow, or <c>null</c> when nothing live is retained (unknown,
    /// expired, or evicted → fail open). Peeks without consuming the record.
    /// </summary>
    public Guid? GetFlowId(WfpFlowKey key)
    {
        if (!_entries.TryGetValue(key, out Entry? entry)) return null;
        return IsExpired(entry, _time.GetUtcNow()) ? null : entry.FlowId;
    }

    /// <summary>
    /// Resolves the original destination the proxy must dial for a redirected connection, or
    /// <c>null</c> when nothing is retained for this flow (unknown, expired, or evicted → fail open).
    /// A resolved record is removed: each redirected connection is consumed exactly once.
    /// </summary>
    public WfpOriginalDestination? Resolve(WfpFlowKey key)
    {
        if (!_entries.TryRemove(key, out Entry? entry)) return null;
        return IsExpired(entry, _time.GetUtcNow()) ? null : entry.Destination;
    }

    /// <summary>Drops a flow's record without consuming it (e.g. a fail-open driver response).</summary>
    public bool Remove(WfpFlowKey key) => _entries.TryRemove(key, out _);

    /// <summary>Removes every expired record. Optional housekeeping; lookups are already fail-open.</summary>
    public int PurgeExpired()
    {
        DateTimeOffset now = _time.GetUtcNow();
        int removed = 0;
        foreach (KeyValuePair<WfpFlowKey, Entry> kvp in _entries)
        {
            if (IsExpired(kvp.Value, now) && _entries.TryRemove(kvp.Key, out _))
                removed++;
        }
        return removed;
    }

    private bool IsExpired(Entry entry, DateTimeOffset now) => now - entry.RegisteredAt >= _options.Ttl;

    private void EvictDownToCapacity(DateTimeOffset now)
    {
        lock (_evictionLock)
        {
            // Drop expired records first; only fall back to oldest-wins if still over capacity.
            foreach (KeyValuePair<WfpFlowKey, Entry> kvp in _entries)
            {
                if (_entries.Count <= _options.Capacity) return;
                if (IsExpired(kvp.Value, now)) _entries.TryRemove(kvp.Key, out _);
            }

            while (_entries.Count > _options.Capacity)
            {
                WfpFlowKey? oldestKey = null;
                DateTimeOffset oldest = DateTimeOffset.MaxValue;
                foreach (KeyValuePair<WfpFlowKey, Entry> kvp in _entries)
                {
                    if (kvp.Value.RegisteredAt < oldest)
                    {
                        oldest = kvp.Value.RegisteredAt;
                        oldestKey = kvp.Key;
                    }
                }

                if (oldestKey is { } key) _entries.TryRemove(key, out _);
                else return;
            }
        }
    }

    private sealed record Entry(Guid FlowId, WfpOriginalDestination Destination, DateTimeOffset RegisteredAt);
}
