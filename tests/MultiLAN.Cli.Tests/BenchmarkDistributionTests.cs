using System.Collections.Concurrent;
using System.Net;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Detection;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Cli.Tests;

public class BenchmarkDistributionTests
{
    [Theory]
    [InlineData("weighted", 1_000_000_000L, 3_000_000_000L, 2, 6)]
    [InlineData("weighted", -1, 0, 4, 4)]
    [InlineData("rr", 1, 3, 4, 4)]
    [InlineData("leastconn", 1, 3, 4, 4)]
    public async Task BothDirectionsAttemptSelectedBindings(string strategy, long slow, long fast,
        int expectedSlow, int expectedFast)
    {
        var source = new AdapterSource(
            TestData.Adapter("LAN A", "a", ipv4Index: 10, speed: slow).Descriptor,
            TestData.Adapter("Other", "b", ipv4Index: 11, speed: 100_000_000_000).Descriptor,
            TestData.Adapter("LAN C", "c", ipv4Index: 12, speed: fast).Descriptor);
        var connector = new RecordingConnector();
        var args = new ArgMap(["--host", "127.0.0.1", "--port", "5201", "--source-port", "5202",
            "--direction", "both", "--nic", "LAN", "--strategy", strategy, "--connections", "8"], "benchmark");

        // The connector records each planned attempt and immediately fails without opening a socket.
        Assert.Equal(1, await Program.CmdBenchmark(args, source, new MultiNicBenchmark(connector)));
        foreach (int port in new[] { 5201, 5202 })
        {
            var attempts = connector.Attempts.Where(a => a.Port == port).ToArray();
            Assert.Equal(8, attempts.Length);
            Assert.Equal(expectedSlow, attempts.Count(a => a.Index == 10));
            Assert.Equal(expectedFast, attempts.Count(a => a.Index == 12));
        }
    }

    private sealed class AdapterSource(params AdapterDescriptor[] adapters) : INetworkAdapterSource
    {
        public IReadOnlyList<AdapterDescriptor> GetAdapters() => adapters;
    }

    private sealed class RecordingConnector : INicBoundConnector
    {
        public ConcurrentBag<(int Port, int Index)> Attempts { get; } = new();

        public Task<NicBoundConnection> ConnectAsync(NicBinding binding, IPEndPoint remote,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            Attempts.Add((remote.Port, binding.InterfaceIndex));
            throw new IOException("Synthetic connection failure.");
        }
    }
}
