using System.Diagnostics;

namespace MultiLAN.Core.Benchmark;

/// <summary>
/// CPU and memory of the process that ran the benchmark, observed around the measurement
/// interval. Values are process-wide: they cannot be attributed to a NIC and must not be
/// summed per NIC. <c>null</c> means "could not be observed", never zero.
/// </summary>
public sealed class ProcessResourceUsage
{
    /// <summary>States interval, denominators and units next to the numbers in the output.</summary>
    public const string MeasurementBasis =
        "benchmark process only (not the peer, not the whole machine); CPU = user and kernel time over DurationSeconds, " +
        "100% of one logical processor = one logical processor fully busy (can exceed 100), " +
        "percent of all = divided by LogicalProcessorCount (available to the process); " +
        "memory = working set in bytes immediately before and after the measurement interval (not a peak); null = not observed";

    /// <summary>Length of the measurement interval, the CPU percentages' time base.</summary>
    public required double ElapsedSeconds { get; init; }

    /// <summary>User + kernel CPU time the process consumed during the interval.</summary>
    public TimeSpan? CpuTime { get; init; }

    /// <summary>Logical processors available to the process.</summary>
    public int? LogicalProcessorCount { get; init; }

    /// <summary>Working set in bytes immediately before the interval.</summary>
    public long? WorkingSetStartBytes { get; init; }

    /// <summary>Working set in bytes immediately after the interval.</summary>
    public long? WorkingSetEndBytes { get; init; }

    /// <summary>Why a value is missing. Kept apart from the per-NIC transfer errors.</summary>
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();

    /// <summary>CPU time / elapsed time. 100 = one logical processor fully busy; can exceed 100.</summary>
    public double? CpuPercentOfOneLogicalProcessor =>
        CpuTime is { } cpu && ElapsedSeconds > 0 ? cpu.TotalSeconds / ElapsedSeconds * 100.0 : null;

    /// <summary>CPU time / (elapsed time x logical processors). 100 = all of them fully busy.</summary>
    public double? CpuPercentOfAllLogicalProcessors =>
        LogicalProcessorCount is > 0 and { } count ? CpuPercentOfOneLogicalProcessor / count : null;
}

/// <summary>Raw process readings. Implementations may throw; the observer absorbs it.</summary>
internal interface IProcessResourceProbe
{
    /// <summary>Cumulative user + kernel CPU time of this process.</summary>
    TimeSpan GetTotalProcessorTime();

    /// <summary>Current working set in bytes; zero or less means the OS query failed.</summary>
    long GetWorkingSetBytes();

    int GetLogicalProcessorCount();
}

internal sealed class CurrentProcessResourceProbe : IProcessResourceProbe
{
    // Process.TotalProcessorTime throws when the query fails, whereas Environment.CpuUsage
    // returns zero, which could not be told apart from a real reading.
    public TimeSpan GetTotalProcessorTime()
    {
        using var process = Process.GetCurrentProcess();
        return process.TotalProcessorTime;
    }

    public long GetWorkingSetBytes() => Environment.WorkingSet;

    public int GetLogicalProcessorCount() => Environment.ProcessorCount;
}

/// <summary>
/// Takes the readings before and after the measurement interval. Never throws: a failed
/// observation becomes a missing value plus a reason, so it cannot cost the transfer result.
/// </summary>
internal sealed class ProcessResourceObserver
{
    private readonly IProcessResourceProbe _probe;
    private readonly List<string> _errors = new();
    private readonly TimeSpan? _cpuStart;
    private readonly long? _workingSetStart;
    private readonly int? _logicalProcessors;

    private ProcessResourceObserver(IProcessResourceProbe probe)
    {
        _probe = probe;
        _logicalProcessors = Read("logical processor count", probe.GetLogicalProcessorCount, v => v > 0);
        _workingSetStart = Read("working set (start)", probe.GetWorkingSetBytes, v => v > 0);
        // CPU last here and first in Stop, so the CPU window hugs the measured interval.
        _cpuStart = Read("CPU time (start)", probe.GetTotalProcessorTime, v => v >= TimeSpan.Zero);
    }

    public static ProcessResourceObserver Start(IProcessResourceProbe probe) => new(probe);

    public ProcessResourceUsage Stop(double elapsedSeconds)
    {
        TimeSpan? cpuEnd = Read("CPU time (end)", _probe.GetTotalProcessorTime, v => v >= TimeSpan.Zero);
        long? workingSetEnd = Read("working set (end)", _probe.GetWorkingSetBytes, v => v > 0);

        TimeSpan? cpu = cpuEnd - _cpuStart;
        if (cpu < TimeSpan.Zero)
        {
            _errors.Add("CPU time: end reading is below the start reading");
            cpu = null;
        }

        return new ProcessResourceUsage
        {
            ElapsedSeconds = elapsedSeconds,
            CpuTime = cpu,
            LogicalProcessorCount = _logicalProcessors,
            WorkingSetStartBytes = _workingSetStart,
            WorkingSetEndBytes = workingSetEnd,
            Errors = _errors.ToArray(),
        };
    }

    private T? Read<T>(string what, Func<T> read, Func<T, bool> isValid) where T : struct
    {
        try
        {
            T value = read();
            if (isValid(value)) return value;
            _errors.Add($"{what}: the OS returned no usable value");
        }
        catch (Exception ex)
        {
            _errors.Add($"{what}: {ex.GetType().Name}: {ex.Message}");
        }
        return null;
    }
}
