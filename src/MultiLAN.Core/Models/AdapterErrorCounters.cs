namespace MultiLAN.Core.Models;

/// <summary>
/// Cumulative per-adapter error/discard packet counters as published by the OS. They are totals
/// since the OS last reset them, not rates. Null means the value could not be read; 0 is a
/// measured zero.
/// </summary>
public sealed record AdapterErrorCounters
{
    /// <summary>All counters unknown.</summary>
    public static AdapterErrorCounters Unknown { get; } = new();

    public long? ReceiveErrors { get; init; }
    public long? ReceiveDiscards { get; init; }
    public long? TransmitErrors { get; init; }
    public long? TransmitDiscards { get; init; }
}
