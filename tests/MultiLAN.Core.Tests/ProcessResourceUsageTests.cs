using System.Net;
using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using MultiLAN.Core.Output;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Process CPU/memory observation of a benchmark run (VELO-121). Arithmetic, missing values
/// and output compatibility use synthetic readings; the loopback runs only assert that real
/// readings are present and sane, never a specific value.
///
/// The loopback runs have a 1 s window and share the thread pool with the rest of the
/// assembly. On a machine with few processors, other tests can delay the receive
/// continuations past that window, leaving 0 bytes on established connections (VELO-270),
/// so this class does not run in parallel with other tests.
/// </summary>
[Collection(NonParallelCollection)]
public class ProcessResourceUsageTests
{
    private const string NonParallelCollection = "Process resource usage (non-parallel)";

    [CollectionDefinition(NonParallelCollection, DisableParallelization = true)]
    public sealed class NonParallelCollectionDefinition;

    private const string HistoricalCsvHeader =
        "NicName,LocalAddress,InterfaceIndex,ConnectionsPlanned,ConnectionsEstablished,UnicastInterfaceApplied," +
        "BytesSent,MbitsPerSecond,Seconds,BytesReceived,Direction";

    private const string ProcessCsvHeader =
        "ProcessCpuTimeMs,ProcessCpuPercentOfOneLogicalProcessor,ProcessCpuPercentOfAllLogicalProcessors," +
        "LogicalProcessorCount,ProcessWorkingSetStartBytes,ProcessWorkingSetEndBytes";

    private const string FailedCsvHeader = "ConnectionsFailed";

    private sealed class FakeProbe : IProcessResourceProbe
    {
        public Queue<Func<TimeSpan>> Cpu { get; } = new();
        public Queue<Func<long>> WorkingSet { get; } = new();
        public Func<int> Processors { get; init; } = () => 8;

        public TimeSpan GetTotalProcessorTime() => Cpu.Dequeue()();
        public long GetWorkingSetBytes() => WorkingSet.Dequeue()();
        public int GetLogicalProcessorCount() => Processors();

        public static FakeProbe Of(double cpuStart, double cpuEnd, long memStart = 100, long memEnd = 200, int processors = 8)
        {
            var p = new FakeProbe { Processors = () => processors };
            p.Cpu.Enqueue(() => TimeSpan.FromSeconds(cpuStart));
            p.Cpu.Enqueue(() => TimeSpan.FromSeconds(cpuEnd));
            p.WorkingSet.Enqueue(() => memStart);
            p.WorkingSet.Enqueue(() => memEnd);
            return p;
        }

        public static FakeProbe AlwaysThrowing()
        {
            var p = new FakeProbe { Processors = () => throw new InvalidOperationException("no count") };
            for (int i = 0; i < 2; i++)
            {
                p.Cpu.Enqueue(() => throw new InvalidOperationException("no cpu"));
                p.WorkingSet.Enqueue(() => throw new InvalidOperationException("no memory"));
            }
            return p;
        }
    }

    private static BenchmarkResult ResultWith(ProcessResourceUsage? usage, BenchmarkDirection direction = BenchmarkDirection.Upload)
    {
        NicBenchmarkResult Nic(string name, int index) => new()
        {
            NicName = name, LocalAddress = "192.168.1." + index, InterfaceIndex = index,
            ConnectionsPlanned = 2, ConnectionsEstablished = 2, Direction = direction, Seconds = 10,
            BytesSent = direction == BenchmarkDirection.Upload ? 1_000_000 : 0,
            BytesReceived = direction == BenchmarkDirection.Download ? 1_000_000 : 0,
        };
        return new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UnixEpoch, DurationSeconds = 10, Host = "192.168.1.50", Port = 5201,
            Strategy = "RoundRobin", Direction = direction, PerNic = new[] { Nic("A", 10), Nic("B", 11) },
            ProcessUsage = usage,
        };
    }

    private static string[] CsvLines(BenchmarkResult result) =>
        OutputFormatter.BenchmarkToCsv(result).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.TrimEnd('\r')).ToArray();

    [Fact]
    public void Usage_IsTheDifferenceBetweenReadings_OverTheElapsedTime()
    {
        // 20 s already consumed before the run must not count: 15 s of CPU in 10 s.
        ProcessResourceUsage usage = ProcessResourceObserver.Start(FakeProbe.Of(20, 35)).Stop(10);

        Assert.Equal(TimeSpan.FromSeconds(15), usage.CpuTime);
        Assert.Equal(150.0, usage.CpuPercentOfOneLogicalProcessor!.Value, 6);
        Assert.Equal(18.75, usage.CpuPercentOfAllLogicalProcessors!.Value, 6);
        Assert.Equal(8, usage.LogicalProcessorCount);
        Assert.Equal(100, usage.WorkingSetStartBytes);
        Assert.Equal(200, usage.WorkingSetEndBytes);
        Assert.Empty(usage.Errors);
    }

    [Fact]
    public void Usage_NoCpuConsumed_IsAMeasuredZero()
    {
        ProcessResourceUsage usage = ProcessResourceObserver.Start(FakeProbe.Of(5, 5)).Stop(10);

        Assert.Equal(TimeSpan.Zero, usage.CpuTime);
        Assert.Equal(0.0, usage.CpuPercentOfOneLogicalProcessor);
        Assert.Empty(usage.Errors);
    }

    [Fact]
    public void Usage_NoElapsedTime_HasNoPercentage()
    {
        ProcessResourceUsage usage = ProcessResourceObserver.Start(FakeProbe.Of(1, 2)).Stop(0);

        Assert.Equal(TimeSpan.FromSeconds(1), usage.CpuTime);
        Assert.Null(usage.CpuPercentOfOneLogicalProcessor);
        Assert.Null(usage.CpuPercentOfAllLogicalProcessors);
    }

    [Fact]
    public void Usage_UnusableReadings_AreMissingWithAReason()
    {
        // CPU going backwards, and the zero a failed working-set or count query returns.
        ProcessResourceUsage usage = ProcessResourceObserver
            .Start(FakeProbe.Of(5, 4, memStart: 0, memEnd: 200, processors: 0)).Stop(10);

        Assert.Null(usage.CpuTime);
        Assert.Null(usage.CpuPercentOfOneLogicalProcessor);
        Assert.Null(usage.LogicalProcessorCount);
        Assert.Null(usage.WorkingSetStartBytes);
        Assert.Equal(200, usage.WorkingSetEndBytes); // an independent reading survives
        Assert.Equal(3, usage.Errors.Count);
    }

    [Fact]
    public void Usage_OneFailedCpuReading_LeavesCpuMissing()
    {
        var probe = new FakeProbe();
        probe.Cpu.Enqueue(() => throw new InvalidOperationException("denied"));
        probe.Cpu.Enqueue(() => TimeSpan.FromSeconds(9)); // must not be reported as the delta
        probe.WorkingSet.Enqueue(() => 1);
        probe.WorkingSet.Enqueue(() => 2);

        ProcessResourceUsage usage = ProcessResourceObserver.Start(probe).Stop(10);

        Assert.Null(usage.CpuTime);
        Assert.Contains("denied", Assert.Single(usage.Errors));
    }

    [Theory]
    [InlineData(BenchmarkDirection.Upload)]
    [InlineData(BenchmarkDirection.Download)]
    public void Json_ReportsProcessValuesOnce_OutsidePerNic(BenchmarkDirection direction)
    {
        ProcessResourceUsage usage = ProcessResourceObserver.Start(FakeProbe.Of(20, 35)).Stop(10);
        using var doc = JsonDocument.Parse(OutputFormatter.BenchmarkToJson(ResultWith(usage, direction)));

        JsonElement p = doc.RootElement.GetProperty("ProcessUsage");
        Assert.Equal(15_000, p.GetProperty("CpuTimeMs").GetDouble(), 6);
        Assert.Equal(150, p.GetProperty("CpuPercentOfOneLogicalProcessor").GetDouble(), 6);
        Assert.Equal(18.75, p.GetProperty("CpuPercentOfAllLogicalProcessors").GetDouble(), 6);
        Assert.Equal(8, p.GetProperty("LogicalProcessorCount").GetInt32());
        Assert.Equal(100, p.GetProperty("WorkingSetStartBytes").GetInt64());
        Assert.Equal(200, p.GetProperty("WorkingSetEndBytes").GetInt64());
        Assert.Contains("working set in bytes", p.GetProperty("MeasurementBasis").GetString());

        // Existing fields and their order are untouched; new ones are appended.
        Assert.Equal(
            new[] { "StartedAtUtc", "DurationSeconds", "Host", "Port", "Strategy", "Direction", "MeasurementBasis", "Totals", "PerNic", "ProcessUsage" },
            doc.RootElement.EnumerateObject().Select(x => x.Name));
        Assert.Equal(
            new[] { "NicName", "LocalAddress", "InterfaceIndex", "ConnectionsPlanned", "ConnectionsEstablished", "UnicastInterfaceApplied",
                    "BytesSent", "BytesReceived", "TransferredBytes", "Direction", "MbitsPerSecond", "Errors", "ObservedRetransmittedBytes", "RetransmissionObservations",
                    "AverageTcpRttMs", "TcpRttSamples", "ConnectionsFailed", "PeakMbitsPerSecond" },
            doc.RootElement.GetProperty("PerNic")[0].EnumerateObject().Select(x => x.Name));
    }

    [Theory]
    [InlineData(BenchmarkDirection.Upload, "1000000,0.800,10.000,0,Upload", "2000000,1.600,10.000,0,Upload")]
    [InlineData(BenchmarkDirection.Download, "0,0.800,10.000,1000000,Download", "0,1.600,10.000,2000000,Download")]
    public void Csv_AppendsProcessColumns_FilledOnTotalOnly(BenchmarkDirection direction, string nicValues, string totalValues)
    {
        ProcessResourceUsage usage = ProcessResourceObserver.Start(FakeProbe.Of(20, 35)).Stop(10);
        string[] lines = CsvLines(ResultWith(usage, direction));

        Assert.Equal(HistoricalCsvHeader + "," + ProcessCsvHeader + ",ObservedRetransmittedBytes,RetransmissionObservations,ConnectionsFailed,PeakMbitsPerSecond,AvgTcpRttMs,TcpRttSamples", lines[0]);
        // Unsampled RTT (VELO-256): empty AvgTcpRttMs field, 0 samples — never a written 0 ms.
        Assert.Equal("A,192.168.1.10,10,2,2,false," + nicValues + ",,,,,,,,0,0,,,0", lines[1]);
        Assert.Equal("B,192.168.1.11,11,2,2,false," + nicValues + ",,,,,,,,0,0,,,0", lines[2]);
        Assert.Equal("TOTAL,,,,4,," + totalValues + ",15000.000,150.000,18.750,8,100,200,,0,0,,,0", lines[3]);
    }

    [Fact]
    public void Output_MissingValues_AreNullOrEmpty_NotZero()
    {
        ProcessResourceUsage usage = ProcessResourceObserver.Start(FakeProbe.AlwaysThrowing()).Stop(10);
        BenchmarkResult result = ResultWith(usage);

        using var doc = JsonDocument.Parse(OutputFormatter.BenchmarkToJson(result));
        JsonElement p = doc.RootElement.GetProperty("ProcessUsage");
        foreach (string name in new[] { "CpuTimeMs", "CpuPercentOfOneLogicalProcessor", "CpuPercentOfAllLogicalProcessors",
                                        "LogicalProcessorCount", "WorkingSetStartBytes", "WorkingSetEndBytes" })
            Assert.Equal(JsonValueKind.Null, p.GetProperty(name).ValueKind);
        Assert.Equal(5, p.GetProperty("Errors").GetArrayLength());

        Assert.EndsWith(",Upload,,,,,,,,0,0,,,0", CsvLines(result)[3]);
    }

    [Fact]
    public void Output_UnobservedResult_StillSerializes()
    {
        BenchmarkResult result = ResultWith(usage: null);
        using var doc = JsonDocument.Parse(OutputFormatter.BenchmarkToJson(result));
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("ProcessUsage").ValueKind);
        Assert.EndsWith(",Upload,,,,,,,,0,0,,,0", CsvLines(result)[3]);
    }

    /// <summary>
    /// A loopback run plus the peer's own byte count, which tells a peer that never streamed
    /// from bytes that were sent but not received before the deadline (VELO-270).
    /// </summary>
    private sealed record LoopbackRun(BenchmarkResult Result, long PeerBytes)
    {
        public string Diagnostics { get; } = Describe(Result, PeerBytes);
    }

    private static string Describe(BenchmarkResult result, long peerBytes)
    {
        string perNic = string.Join(Environment.NewLine, result.PerNic.Select(n =>
            $"{n.NicName}: connections established={n.ConnectionsEstablished}/{n.ConnectionsPlanned}, " +
            $"failed={n.ConnectionsFailed}, bytes sent={n.BytesSent}, bytes received={n.BytesReceived}, " +
            $"transfer errors=[{string.Join("; ", n.Errors)}]"));
        string observationErrors = result.ProcessUsage is { } usage
            ? $"[{string.Join("; ", usage.Errors)}]"
            : "process usage missing";
        string peer = result.Direction == BenchmarkDirection.Download ? "source bytes sent" : "sink bytes received";
        return
            $"{result.Direction}: bytes transferred={result.TotalTransferredBytes}, " +
            $"Mbit/s={result.TotalMbitsPerSecond}, duration={result.DurationSeconds}s, {peer}={peerBytes}" + Environment.NewLine +
            perNic + Environment.NewLine + $"Observation errors: {observationErrors}" + Environment.NewLine +
            $"Thread pool after the run: threads={ThreadPool.ThreadCount}, pending={ThreadPool.PendingWorkItemCount}, " +
            $"processors={Environment.ProcessorCount}";
    }

    private static async Task<LoopbackRun> RunLoopbackAsync(BenchmarkDirection direction, IProcessResourceProbe? probe = null)
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();

        var connector = new NicBoundConnector(applyUnicastInterface: false);
        MultiNicBenchmark benchmark = probe is null ? new(connector) : new(connector, probe);
        BenchmarkResult result = await benchmark.RunAsync(
            new[] { new NicBinding("loopback", IPAddress.Loopback, 0) },
            new BenchmarkOptions
            {
                Host = "127.0.0.1",
                Port = direction == BenchmarkDirection.Download ? source.Port : sink.Port,
                ConnectionCount = 2,
                DurationSeconds = 1,
                Direction = direction,
            });
        return new LoopbackRun(result, direction == BenchmarkDirection.Download ? source.BytesSent : sink.BytesReceived);
    }

    [Theory]
    [InlineData(BenchmarkDirection.Upload)]
    [InlineData(BenchmarkDirection.Download)]
    public async Task Benchmark_ObservesTheRealProcess_OverLoopback(BenchmarkDirection direction)
    {
        LoopbackRun run = await RunLoopbackAsync(direction);
        BenchmarkResult result = run.Result;

        Assert.True(result.TotalTransferredBytes > 0, $"Expected positive transferred bytes. {run.Diagnostics}");
        Assert.True(result.ProcessUsage is { Errors.Count: 0 }, $"Expected no observation errors. {run.Diagnostics}");
        ProcessResourceUsage usage = result.ProcessUsage!;
        Assert.Equal(result.DurationSeconds, usage.ElapsedSeconds);
        Assert.True(usage.CpuTime >= TimeSpan.Zero);
        Assert.True(usage.CpuPercentOfAllLogicalProcessors >= 0);
        Assert.True(usage.WorkingSetStartBytes > 0);
        Assert.True(usage.WorkingSetEndBytes > 0);
    }

    [Theory]
    [InlineData(BenchmarkDirection.Upload)]
    [InlineData(BenchmarkDirection.Download)]
    public async Task Benchmark_FailedObservation_KeepsTheTransferResult(BenchmarkDirection direction)
    {
        LoopbackRun run = await RunLoopbackAsync(direction, FakeProbe.AlwaysThrowing());
        BenchmarkResult result = run.Result;
        string diagnostics = run.Diagnostics;

        Assert.True(result.TotalTransferredBytes > 0, $"Expected positive transferred bytes. {diagnostics}");
        Assert.True(result.TotalMbitsPerSecond > 0, $"Expected positive throughput. {diagnostics}");
        Assert.All(result.PerNic, n =>
            Assert.True(n.Errors.Count == 0, $"Expected no transfer errors. {diagnostics}"));
        Assert.True(result.ProcessUsage is { Errors.Count: > 0 }, $"Expected observation errors. {diagnostics}");
        Assert.Null(result.ProcessUsage!.CpuTime);
        Assert.Null(result.ProcessUsage.WorkingSetEndBytes);
    }

    [Theory]
    [InlineData(BenchmarkDirection.Upload)]
    [InlineData(BenchmarkDirection.Download)]
    public async Task Benchmark_SlowStartObservation_DoesNotConsumeTheMeasurementWindow(BenchmarkDirection direction)
    {
        // The start readings take longer than the whole 1 s run.
        var probe = new FakeProbe { Processors = () => { Thread.Sleep(1500); return 8; } };
        probe.Cpu.Enqueue(() => TimeSpan.FromSeconds(1));
        probe.Cpu.Enqueue(() => TimeSpan.FromSeconds(2));
        probe.WorkingSet.Enqueue(() => 100);
        probe.WorkingSet.Enqueue(() => 200);

        LoopbackRun run = await RunLoopbackAsync(direction, probe);
        BenchmarkResult result = run.Result;

        Assert.True(result.TotalTransferredBytes > 0, $"Expected positive transferred bytes. {run.Diagnostics}");
        Assert.InRange(result.DurationSeconds, 0.9, 30);
        Assert.Equal(TimeSpan.FromSeconds(1), result.ProcessUsage!.CpuTime);
    }
}
