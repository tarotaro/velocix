using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Benchmark;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Service.Engine;
using MultiLAN.Service.Proxy;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-31 end-to-end: the real GUI client enables/disables the service-hosted proxy over the
/// named pipe, real SOCKS5 traffic flows through the session engine (and shows up in the
/// engine statistics the dashboard reads), NIC rebuilds restart the listener on the same port,
/// and stop / service stop release the port.
///
/// Physical egress-NIC pinning cannot be observed on loopback (real-machine gate,
/// docs/BROWSER_PROXY.md §5.4). The proxy policy seam disables the built-in exclusions only so
/// loopback destinations are accelerated through the engine; loop prevention stays on.
/// </summary>
public class ServiceProxyIntegrationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static string UniquePipeName() => $"MultiLAN.Ipc.Tests.{Guid.NewGuid():N}";

    private static ProxyController.PolicyFactory LoopbackPolicy => (listen, bindings) =>
        new DestinationPolicy(new DestinationPolicyOptions
        {
            Bindings = bindings,
            ProxyListenEndPoint = listen,
            UseBuiltInExclusions = false,
        });

    private static MultiLANServiceHost CreateHost(string pipeName, MutableAdapterSource source) => new(
        new MultiLANServiceOptions
        {
            PipeName = pipeName,
            NicRefreshInterval = TimeSpan.FromHours(1), // tests drive RefreshNow()
            AcceptLoopRetryDelay = TimeSpan.FromMilliseconds(5),
        },
        adapterSource: source,
        pipeFactory: () => TestPipes.CreateServer(pipeName),
        proxyPolicyFactory: LoopbackPolicy);

    private static IpcServiceConnection CreateClient(string pipeName)
    {
        var options = new IpcServiceConnectionOptions
        {
            PipeName = pipeName,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(10),
        };
        return new IpcServiceConnection(options, new NamedPipeIpcTransport(options));
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<bool> IsListeningAsync(int port)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, port), cts.Token);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Minimal SOCKS5 (no auth) CONNECT to an IPv4 destination; returns the connected socket.</summary>
    private static async Task<Socket> Socks5ConnectAsync(int proxyPort, IPEndPoint destination)
    {
        var s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await s.ConnectAsync(new IPEndPoint(IPAddress.Loopback, proxyPort));
        await s.SendAsync(new byte[] { 5, 1, 0 });
        byte[] method = await ReadExactlyAsync(s, 2);
        Assert.Equal(new byte[] { 5, 0 }, method);

        byte[] req = new byte[10];
        req[0] = 5; req[1] = 1; req[2] = 0; req[3] = 1;
        destination.Address.GetAddressBytes().CopyTo(req, 4);
        req[8] = (byte)(destination.Port >> 8);
        req[9] = (byte)destination.Port;
        await s.SendAsync(req);
        byte[] reply = await ReadExactlyAsync(s, 10);
        Assert.Equal(0, reply[1]); // succeeded
        return s;
    }

    private static async Task<byte[]> ReadExactlyAsync(Socket s, int count)
    {
        var buf = new byte[count];
        int read = 0;
        using var cts = new CancellationTokenSource(Timeout);
        while (read < count)
        {
            int n = await s.ReceiveAsync(buf.AsMemory(read), SocketFlags.None, cts.Token);
            if (n == 0) throw new IOException($"closed after {read}/{count} bytes");
            read += n;
        }
        return buf;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + Timeout;
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(25);
        Assert.True(condition());
    }

    [Fact]
    public async Task GuiEnable_ProxyCarriesTraffic_ThroughSessionEngine_ThenDisableReleasesPort()
    {
        string pipe = UniquePipeName();
        await using var host = CreateHost(pipe, new MutableAdapterSource());
        await host.StartAsync();
        await using var client = CreateClient(pipe);
        await client.ConnectAsync();

        // Default after start: disabled, supported, and acceleration is not reported.
        Assert.True(client.Current.ProxyControlSupported);
        Assert.Equal(IpcProxyState.Disabled, client.Current.Proxy!.State);
        Assert.False(client.Current.IsAccelerationActive);

        int port = FreePort();
        ProxyCommandResult started = await client.StartProxyAsync(port);
        Assert.True(started.Success, started.Error);
        Assert.Equal(IpcProxyState.Running, started.Status!.State);
        Assert.Equal($"127.0.0.1:{port}", started.Status.ListenEndPoint);
        Assert.False(started.Status.SystemProxyModified);
        Assert.True(client.Current.IsAccelerationActive);
        Assert.True(await IsListeningAsync(port));

        // Real traffic through the proxy lands on the session engine (dashboard statistics).
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();
        byte[] payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        using (Socket s = await Socks5ConnectAsync(port, new IPEndPoint(IPAddress.Loopback, sink.Port)))
        {
            await s.SendAsync(payload);
            await WaitUntilAsync(() => sink.BytesReceived >= payload.Length);
        }

        await WaitUntilAsync(() => host.Proxy.GetStatus().Accelerated == 1);
        await client.RefreshAsync();
        Assert.Equal(1, client.Current.Proxy!.Accelerated);
        Assert.Contains(client.Current.Proxy.PerNic, n => n.NicName is "ether-a" or "ether-b");
        Assert.True(client.Current.Statistics!.TotalBytesSent >= payload.Length,
            $"engine statistics should include proxied bytes (got {client.Current.Statistics.TotalBytesSent})");

        ProxyCommandResult stopped = await client.StopProxyAsync();
        Assert.True(stopped.Success, stopped.Error);
        Assert.Equal(IpcProxyState.Disabled, stopped.Status!.State);
        Assert.False(client.Current.IsAccelerationActive);
        Assert.False(await IsListeningAsync(port));

        await host.StopAsync();
    }

    // VELO-292: the service log says why a silent tunnel ended, without naming its destination.
    [Fact]
    public async Task IdleTunnel_IsClosed_AndLoggedWithoutDestination()
    {
        using var logs = new CapturingLoggerFactory();
        await using var session = new EngineSession(null, new Logger<EngineSession>(logs));
        var bindings = new[] { new NicBinding("ether-a", IPAddress.Loopback, 0) };
        session.Rebuild(bindings, new Dictionary<string, long>());
        await using var proxy = new ProxyController(session, new Logger<ProxyController>(logs),
            (listen, b) => new DestinationPolicy(new DestinationPolicyOptions { Bindings = b, ProxyListenEndPoint = listen, UseBuiltInExclusions = false }),
            port => LocalProxyOptions.Create(new IPEndPoint(IPAddress.Loopback, port), idleTimeout: TimeSpan.FromMilliseconds(300)));
        int port = FreePort();
        await proxy.StartAsync(port);
        await using var sink = new TcpSink(IPAddress.Loopback, 0);
        sink.Start();

        using Socket s = await Socks5ConnectAsync(port, new IPEndPoint(IPAddress.Loopback, sink.Port));
        await WaitUntilAsync(() => logs.WithMessageContaining(LocalProxyServer.IdleTimeoutError).Count == 1);

        CapturedLogEntry entry = Assert.Single(logs.WithMessageContaining(LocalProxyServer.IdleTimeoutError));
        Assert.Equal(LogLevel.Debug, entry.Level);
        Assert.DoesNotContain($"{sink.Port}", entry.Message);
        Assert.DoesNotContain("127.0.0.1", entry.Message);
    }

    [Fact]
    public async Task ServiceStop_ReleasesPort_AndEnablementIsNotPersisted()
    {
        string pipe = UniquePipeName();
        await using var host = CreateHost(pipe, new MutableAdapterSource());
        await host.StartAsync();

        int port = FreePort();
        await host.Proxy.StartAsync(port);
        Assert.True(await IsListeningAsync(port));

        await host.StopAsync();
        Assert.False(await IsListeningAsync(port));
        Assert.Equal(IpcProxyState.Disabled, host.Proxy.GetStatus().State);

        // Next service lifetime starts with the proxy disabled (explicit per-run opt-in).
        await host.StartAsync();
        Assert.Equal(IpcProxyState.Disabled, host.Proxy.GetStatus().State);
        Assert.False(await IsListeningAsync(port));
        await host.StopAsync();
    }

    [Fact]
    public async Task NicChanges_RestartOnSamePort_WaitWithoutNics_ResumeWhenTheyReturn()
    {
        string pipe = UniquePipeName();
        var source = new MutableAdapterSource();
        await using var host = CreateHost(pipe, source);
        await host.StartAsync();

        int port = FreePort();
        await host.Proxy.StartAsync(port);

        // NIC set changes → engine rebuilt → proxy back on the same port with the new engine.
        source.Remove("ether-b");
        host.RefreshNow();
        IpcProxyStatusResult afterRebuild = host.Proxy.GetStatus();
        Assert.Equal(IpcProxyState.Running, afterRebuild.State);
        Assert.Equal(port, afterRebuild.Port);
        Assert.True(await IsListeningAsync(port));

        // No candidate left → enabled but not listening (fail fast for configured clients).
        source.Remove("ether-a");
        host.RefreshNow();
        IpcProxyStatusResult waiting = host.Proxy.GetStatus();
        Assert.Equal(IpcProxyState.WaitingForNics, waiting.State);
        Assert.True(waiting.Enabled);
        Assert.False(await IsListeningAsync(port));
        Assert.False(host.BuildStatus().AccelerationActive);

        // Candidate returns → resumes automatically on the same port.
        source.AddEthernet("ether-a", "Intel 2.5G Ethernet", "127.0.0.1", 0);
        host.RefreshNow();
        Assert.Equal(IpcProxyState.Running, host.Proxy.GetStatus().State);
        Assert.True(await IsListeningAsync(port));
        Assert.True(host.BuildStatus().AccelerationActive);

        await host.StopAsync();
    }

    [Fact]
    public async Task Enable_PortInUse_FailsWithReason_AndStaysDisabled()
    {
        string pipe = UniquePipeName();
        await using var host = CreateHost(pipe, new MutableAdapterSource());
        await host.StartAsync();
        await using var client = CreateClient(pipe);
        await client.ConnectAsync();

        var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        try
        {
            int port = ((IPEndPoint)squatter.LocalEndpoint).Port;
            ProxyCommandResult result = await client.StartProxyAsync(port);

            Assert.False(result.Success);
            Assert.Equal(IpcErrorCode.OperationFailed, result.ErrorCode);
            IpcProxyStatusResult status = host.Proxy.GetStatus();
            Assert.Equal(IpcProxyState.Disabled, status.State);
            Assert.False(status.Enabled);
            Assert.Contains("Last enable attempt failed", status.Detail);
        }
        finally
        {
            squatter.Stop();
        }

        await host.StopAsync();
    }
}
