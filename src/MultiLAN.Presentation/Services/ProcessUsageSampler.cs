using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// Derives the service process's CPU percentage from its cumulative CPU time in consecutive
/// snapshots. Like the throughput sampler it reports "not measured" (null) instead of a guess:
/// on the first reading, after a disconnect or a service restart, when the processor count changes,
/// and for implausible readings.
/// </summary>
public sealed class ProcessUsageSampler
{
    // A manual refresh racing the poll: too short to divide by.
    private const double MinIntervalMilliseconds = 250;

    private IpcProcessUsage? _baseline;

    /// <summary>CPU use between the last two readings, 0–100% of all processors; null = not measured.</summary>
    public double? CpuPercent { get; private set; }

    /// <summary>Working set in the latest reading; null = not measured.</summary>
    public long? WorkingSetBytes { get; private set; }

    public void Add(ServiceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        IpcProcessUsage? usage = snapshot.Availability == ServiceAvailability.Connected ? snapshot.ProcessUsage : null;
        WorkingSetBytes = usage is { WorkingSetBytes: > 0 } ? usage.WorkingSetBytes : null;

        if (usage is null || !IsPlausible(usage))
        {
            _baseline = null;
            CpuPercent = null;
            return;
        }

        if (_baseline is not { } before || before.ProcessId != usage.ProcessId
            || before.ProcessorCount != usage.ProcessorCount
            || usage.CpuTimeMilliseconds < before.CpuTimeMilliseconds
            || usage.ClockMilliseconds < before.ClockMilliseconds)
        {
            _baseline = usage;
            CpuPercent = null;
            return;
        }

        double elapsed = usage.ClockMilliseconds - before.ClockMilliseconds;
        if (elapsed < MinIntervalMilliseconds) return; // keep the last value; the next reading covers the whole span

        _baseline = usage;
        double percent = (usage.CpuTimeMilliseconds - before.CpuTimeMilliseconds) / elapsed / usage.ProcessorCount * 100;
        CpuPercent = Math.Min(percent, 100); // the two clocks have different granularity
    }

    private static bool IsPlausible(IpcProcessUsage usage)
        => usage.ProcessId > 0
           && usage.ProcessorCount > 0
           && double.IsFinite(usage.CpuTimeMilliseconds) && usage.CpuTimeMilliseconds >= 0
           && double.IsFinite(usage.ClockMilliseconds) && usage.ClockMilliseconds >= 0;
}
