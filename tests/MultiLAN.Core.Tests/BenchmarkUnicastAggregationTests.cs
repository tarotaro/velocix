using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Per-NIC aggregation of <see cref="NicBenchmarkResult.UnicastInterfaceApplied"/> with scripted
/// flags over loopback sockets. These tests do not verify real *_UNICAST_IF or packet egress.
/// </summary>
public class BenchmarkUnicastAggregationTests
{
    // Never dialed: the scripted connector uses them only to tell the directions apart.
    private const int UploadPort = 1001;
    private const int DownloadPort = 1002;

    private static readonly NicBinding A = new("NIC-A", IPAddress.Loopback, 0);
    private static readonly NicBinding B = new("NIC-B", IPAddress.Loopback, 0);

    /// <summary>
    /// Each script character is one connect on that port and NIC: T = applied, F = not applied,
    /// x = refused. Cancellation is ignored so a slow host cannot change the counts.
    /// </summary>
    private sealed class FlagConnector(bool sequential) : INicBoundConnector, IDisposable
    {
        private readonly ConcurrentDictionary<(int Port, string Nic), ConcurrentQueue<char>> _scripts = new();
        private readonly ConcurrentBag<Socket> _peers = new();
        private readonly SemaphoreSlim _turn = new(1);

        public FlagConnector Script(int port, NicBinding nic, string flags)
        {
            _scripts[(port, nic.NicName)] = new ConcurrentQueue<char>(flags);
            return this;
        }

        public async Task<NicBoundConnection> ConnectAsync(
            NicBinding binding, IPEndPoint remote, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            if (sequential) await _turn.WaitAsync(CancellationToken.None);

            Assert.True(_scripts[(remote.Port, binding.NicName)].TryDequeue(out char flag));
            if (flag == 'x')
            {
                if (sequential) _turn.Release();
                throw new SocketException((int)SocketError.ConnectionRefused);
            }

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(listener.LocalEndpoint, CancellationToken.None);
            Socket peer = await listener.AcceptSocketAsync(CancellationToken.None);
            _peers.Add(peer);

            if (sequential)
            {
                // The peer sees data (upload) or the close after EOF (download) only once the
                // benchmark has recorded this connection, so the next connect is recorded after it.
                peer.Shutdown(SocketShutdown.Send);
                _ = peer.ReceiveAsync(new byte[1], SocketFlags.None)
                    .ContinueWith(_ => _turn.Release(), TaskScheduler.Default);
            }

            return new NicBoundConnection
            {
                Socket = socket,
                Binding = binding,
                UnicastInterfaceApplied = flag == 'T',
            };
        }

        public void Dispose()
        {
            foreach (Socket peer in _peers) peer.Dispose();
        }
    }

    private static BenchmarkOptions Options(int connections, BenchmarkDirection direction = BenchmarkDirection.Upload) => new()
    {
        Host = "127.0.0.1",
        Port = direction == BenchmarkDirection.Upload ? UploadPort : DownloadPort,
        Direction = direction,
        ConnectionCount = connections,
        DurationSeconds = 1,
        Strategy = LoadBalancingStrategy.RoundRobin,
    };

    private static void AssertNic(BenchmarkResult result, NicBinding nic, int established, bool applied)
    {
        NicBenchmarkResult actual = Assert.Single(result.PerNic, n => n.NicName == nic.NicName);
        Assert.Equal(established, actual.ConnectionsEstablished);
        Assert.Equal(applied, actual.UnicastInterfaceApplied);
    }

    [Theory]
    [InlineData("TF", 2, false)]
    [InlineData("FT", 2, false)]
    [InlineData("TFT", 3, false)]
    [InlineData("TT", 2, true)]
    [InlineData("FF", 2, false)]
    [InlineData("xx", 0, false)]
    [InlineData("xT", 1, true)] // a failed connect is not an established one
    [InlineData("Tx", 1, true)]
    public async Task Sequential_TrueOnlyWhenEveryEstablishedConnectionApplied(string flags, int established, bool applied)
    {
        foreach (var direction in new[] { BenchmarkDirection.Upload, BenchmarkDirection.Download })
        {
            BenchmarkOptions options = Options(flags.Length, direction);
            using var connector = new FlagConnector(sequential: true).Script(options.Port, A, flags);

            BenchmarkResult result = await new MultiNicBenchmark(connector)
                .RunAsync(new[] { A }, options).WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(direction, result.Direction);
            Assert.Equal(flags.Length, Assert.Single(result.PerNic).ConnectionsPlanned);
            AssertNic(result, A, established, applied);
        }
    }

    [Theory]
    [InlineData("TF", "TT", false, true)]
    [InlineData("FT", "TT", false, true)]
    [InlineData("TT", "FT", true, false)]
    public async Task Sequential_NicsAreAggregatedSeparately(string flagsA, string flagsB, bool appliedA, bool appliedB)
    {
        using var connector = new FlagConnector(sequential: true)
            .Script(UploadPort, A, flagsA).Script(UploadPort, B, flagsB);

        BenchmarkResult result = await new MultiNicBenchmark(connector)
            .RunAsync(new[] { A, B }, Options(4)).WaitAsync(TimeSpan.FromSeconds(30));

        AssertNic(result, A, 2, appliedA);
        AssertNic(result, B, 2, appliedB);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(15)]
    [InlineData(31)]
    public async Task Parallel_OneUnappliedConnectionIsNotHidden(int unappliedIndex)
    {
        const int perNic = 32;
        string mixed = new string('T', unappliedIndex) + "F" + new string('T', perNic - unappliedIndex - 1);
        using var connector = new FlagConnector(sequential: false)
            .Script(UploadPort, A, mixed).Script(UploadPort, B, new string('T', perNic));

        BenchmarkResult result = await new MultiNicBenchmark(connector)
            .RunAsync(new[] { A, B }, Options(perNic * 2)).WaitAsync(TimeSpan.FromSeconds(30));

        AssertNic(result, A, perNic, applied: false);
        AssertNic(result, B, perNic, applied: true);
    }

    [Theory]
    [InlineData("TT", "TF", true, false)]
    [InlineData("FT", "TT", false, true)]
    public async Task Bidirectional_DirectionsAreAggregatedSeparately(
        string upload, string download, bool uploadApplied, bool downloadApplied)
    {
        // NIC-B mirrors NIC-A, so mixing either directions or NICs changes a result.
        using var connector = new FlagConnector(sequential: false)
            .Script(UploadPort, A, upload).Script(DownloadPort, A, download)
            .Script(UploadPort, B, download).Script(DownloadPort, B, upload);

        IReadOnlyList<BenchmarkResult> results = await new MultiNicBenchmark(connector)
            .RunBidirectionalAsync(new[] { A, B }, Options(4), DownloadPort).WaitAsync(TimeSpan.FromSeconds(30));

        BenchmarkResult up = Assert.Single(results, r => r.Direction == BenchmarkDirection.Upload);
        BenchmarkResult down = Assert.Single(results, r => r.Direction == BenchmarkDirection.Download);
        AssertNic(up, A, 2, uploadApplied);
        AssertNic(down, A, 2, downloadApplied);
        AssertNic(up, B, 2, downloadApplied);
        AssertNic(down, B, 2, uploadApplied);
    }
}
