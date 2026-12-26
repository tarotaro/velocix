using MultiLAN.Core.Benchmark;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>The benchmark table shows process CPU/memory once and never prints a missing value as 0 (VELO-121).</summary>
public class BenchmarkTableTests
{
    private static string Print(ProcessResourceUsage? usage)
    {
        var output = new StringWriter();
        Program.PrintBenchmarkTable(new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UnixEpoch, DurationSeconds = 10, Host = "10.0.0.1", Port = 5201,
            Strategy = "RoundRobin",
            PerNic = new[]
            {
                new NicBenchmarkResult { NicName = "NIC-A", LocalAddress = "10.0.0.5", InterfaceIndex = 7, Seconds = 10 },
                new NicBenchmarkResult { NicName = "NIC-B", LocalAddress = "10.0.0.6", InterfaceIndex = 8, Seconds = 10 },
            },
            ProcessUsage = usage,
        }, output);
        return output.ToString();
    }

    [Fact]
    public void ProcessValues_AreShownOnce()
    {
        string table = Print(new ProcessResourceUsage
        {
            ElapsedSeconds = 10, CpuTime = TimeSpan.FromSeconds(15), LogicalProcessorCount = 8,
            WorkingSetStartBytes = 40_000_000, WorkingSetEndBytes = 50_000_000,
        });
        Assert.Contains($"Process CPU: 15000 ms = {150.0:F1}% of one logical processor, {18.75:F1}% of all 8", table);
        Assert.Contains($"before={40.0:F1} MB after={50.0:F1} MB", table);
        Assert.Equal(2, table.Split("Process CPU:").Length);
    }

    [Fact]
    public void MissingValues_AreNotPrintedAsZero()
    {
        string table = Print(new ProcessResourceUsage { ElapsedSeconds = 10, Errors = new[] { "CPU time (end): denied" } });
        Assert.Contains("Process CPU: n/a ms = n/a% of one logical processor, n/a% of all n/a", table);
        Assert.Contains("before=n/a MB after=n/a MB", table);
        Assert.Contains("! process: CPU time (end): denied", table);
    }

    [Fact]
    public void UnobservedRun_OmitsTheProcessLines() => Assert.DoesNotContain("Process", Print(null));
}
