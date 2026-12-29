using System.Text.Json;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using MultiLAN.Core.Output;
using System.Globalization;
using System.Net;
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

    [Theory]
    [InlineData(BenchmarkDirection.Upload, 5000000000L, 2, "5000000000 (2/2)")]
    [InlineData(BenchmarkDirection.Upload, 17L, 1, "17 subtotal (1/2)")]
    [InlineData(BenchmarkDirection.Upload, 0L, 2, "0 (2/2)")]
    [InlineData(BenchmarkDirection.Upload, null, 0, "unavailable (0/2)")]
    [InlineData(BenchmarkDirection.Download, null, 0, "not applicable")]
    public void RetransmissionOutput(BenchmarkDirection direction, long? bytes, int observed, string cell)
    {
        var result = new BenchmarkResult
        {
            StartedAtUtc = DateTimeOffset.UnixEpoch, DurationSeconds = 1, Host = "localhost", Port = 5201,
            Strategy = "RoundRobin", Direction = direction,
            PerNic = new[] { new NicBenchmarkResult
            {
                NicName = "NIC-A", LocalAddress = "127.0.0.1", InterfaceIndex = 1, Direction = direction,
                ConnectionsEstablished = 2, ObservedRetransmittedBytes = bytes, RetransmissionObservations = observed,
            } },
        };

        var output = new StringWriter();
        Program.PrintBenchmarkTable(result, output);
        var rows = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.EndsWith(cell, rows[^2]);
        Assert.EndsWith(cell, rows[^1]);

        var csv = OutputFormatter.BenchmarkToCsv(result).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        // VELO-157 appends ConnectionsFailed after the retransmission columns, so they are no longer last.
        Assert.EndsWith(",ObservedRetransmittedBytes,RetransmissionObservations,ConnectionsFailed,PeakMbitsPerSecond", csv[0]);
        foreach (string row in csv.Skip(1))
        {
            var fields = row.Split(',');
            Assert.Equal("2", fields[4]);
            Assert.Equal(direction.ToString(), fields[10]);
            Assert.Equal(bytes?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "", fields[^4]);
            Assert.Equal(observed.ToString(), fields[^3]);
            Assert.Equal("0", fields[^2]);
        }

        using var json = JsonDocument.Parse(OutputFormatter.BenchmarkToJson(result));
        var root = json.RootElement;
        Assert.Equal(direction.ToString(), root.GetProperty("Direction").GetString());
        foreach (var record in new[] { root.GetProperty("PerNic")[0], root.GetProperty("Totals") })
        {
            Assert.Equal(bytes, record.GetProperty("ObservedRetransmittedBytes").Deserialize<long?>());
            Assert.Equal(observed, record.GetProperty("RetransmissionObservations").GetInt32());
        }
        Assert.Equal(2, root.GetProperty("Totals").GetProperty("TotalConnectionsEstablished").GetInt32());
        Assert.Equal(2, root.GetProperty("PerNic")[0].GetProperty("ConnectionsEstablished").GetInt32());
    }

    [Fact]
    public async Task BidirectionalLoopbackPeaksReachAllThreeFormats()
    {
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        await using var source = new TcpSource(IPAddress.Loopback, 0);
        sink.Start();
        source.Start();
        var results = await new MultiNicBenchmark(new NicBoundConnector(false)).RunBidirectionalAsync(
            [new NicBinding("loopback", IPAddress.Loopback, 0)],
            new BenchmarkOptions { Host = "127.0.0.1", Port = sink.Port, ConnectionCount = 1, DurationSeconds = 2 },
            source.Port);
        using var json = JsonDocument.Parse(OutputFormatter.BenchmarkToJson(results));
        for (int i = 0; i < results.Count; i++)
        {
            var leg = results[i];
            var peak = Assert.IsType<double>(leg.TotalPeakMbitsPerSecond);
            Assert.True(peak > 0);
            Assert.Equal(peak, Assert.Single(leg.PerNic).PeakMbitsPerSecond);
            var report = json.RootElement[i];
            Assert.Equal(peak, report.GetProperty("Totals").GetProperty("TotalPeakMbitsPerSecond").GetDouble());
            Assert.Equal(peak, report.GetProperty("PerNic")[0].GetProperty("PeakMbitsPerSecond").GetDouble());
            var csv = OutputFormatter.BenchmarkToCsv(leg).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
            Assert.EndsWith(",PeakMbitsPerSecond", csv[0]);
            Assert.All(csv.Skip(1), line => Assert.EndsWith("," + peak.ToString("F3", CultureInfo.InvariantCulture), line));
            var table = new StringWriter();
            Program.PrintBenchmarkTable(leg, table);
            Assert.Contains("Peak Mbps", table.ToString());
            Assert.Contains(peak.ToString("F1"), table.ToString());
        }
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
