using MultiLAN.Core.Engine;
using Xunit;

namespace MultiLAN.Cli.Tests;

/// <summary>The CLI statistics table never prints a missing value as a number (VELO-102).</summary>
public class EngineStatsTableTests
{
    private static string Print(TimeSpan? latency, TimeSpan? rtt, int rttSamples)
    {
        var stats = new EngineStatistics
        {
            GeneratedAtUtc = DateTimeOffset.UnixEpoch,
            Strategy = "LeastConnections",
            PerNic = new[]
            {
                new NicStatistics
                {
                    NicName = "NIC-A", LocalAddress = "10.0.0.5", InterfaceIndex = 7,
                    AverageConnectLatency = latency, AverageTcpRtt = rtt, TcpRttSamples = rttSamples,
                },
            },
            AverageConnectLatency = latency,
            AverageTcpRtt = rtt,
            TcpRttSamples = rttSamples,
            Failures = Array.Empty<ConnectionFailureInfo>(),
        };
        var output = new StringWriter();
        Program.PrintEngineStats(stats, 1, Array.Empty<string>(), output);
        return output.ToString();
    }

    private static string[] NicColumns(string table) => table
        .Split('\n').Single(l => l.StartsWith("NIC-A", StringComparison.Ordinal))
        .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    [Fact]
    public void MeasuredRtt_IsShownNextToConnectLatency()
    {
        string table = Print(TimeSpan.FromMilliseconds(12), TimeSpan.FromMilliseconds(3.25), 4);
        Assert.Contains($"avg={3.25:F2} ms over 4 connection(s)", table);
        Assert.Equal(new[] { $"{12.0:F1}", $"{3.25:F2}" }, NicColumns(table)[^2..]);
    }

    [Fact]
    public void MissingRtt_IsNotMeasured_EvenWhenConnectLatencyIsKnown()
    {
        string table = Print(TimeSpan.FromMilliseconds(12), null, 0);
        Assert.Contains("TCP RTT (TCP_INFO): not measured", table);
        Assert.Equal(new[] { $"{12.0:F1}", "n/a" }, NicColumns(table)[^2..]);
    }

    [Fact]
    public void MissingConnectLatency_IsNotShownAsZero() =>
        Assert.Equal(new[] { "n/a", "n/a" }, NicColumns(Print(null, null, 0))[^2..]);
}
