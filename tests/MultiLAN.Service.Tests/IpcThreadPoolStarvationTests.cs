using System.Diagnostics;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services.Ipc;
using Xunit;

namespace MultiLAN.Service.Tests;

/// <summary>
/// VELO-105. NamedPipeClientStream.ConnectAsync only queues a thread-pool work item. When all pool
/// threads are blocked it does not run before the connect timeout, and an idle, healthy service is
/// reported as unreachable. On Windows, idle servers with synchronous pipes caused exactly that.
/// Unix pipes are sockets and never block a thread, so there this test cannot detect a regression.
/// </summary>
public sealed class IpcThreadPoolStarvationTests
{
    [Fact]
    public async Task IdleProductionServers_DoNotStarveClientConnects()
    {
        ThreadPool.GetMinThreads(out int minThreads, out _);
        var hosts = new List<MultiLANServiceHost>();
        try
        {
            // More idle servers than the pool creates threads for without delay.
            for (int i = 0; i < minThreads * 3; i++)
            {
                var host = new MultiLANServiceHost(
                    new MultiLANServiceOptions
                    {
                        PipeName = G2Gui.UniquePipeName(),
                        NicRefreshInterval = TimeSpan.FromHours(1),
                    },
                    adapterSource: new MutableAdapterSource());
                hosts.Add(host);
                await host.StartAsync();
            }

            string pipe = G2Gui.UniquePipeName();
            await using var target = new MultiLANServiceHost(
                new MultiLANServiceOptions { PipeName = pipe, NicRefreshInterval = TimeSpan.FromHours(1) },
                adapterSource: new MutableAdapterSource());
            await target.StartAsync();

            // The G2 client options, including their 1 s connect timeout.
            var transport = new NamedPipeIpcTransport(G2Gui.ClientOptions(pipe));
            var clock = Stopwatch.StartNew();
            for (int i = 1; i <= 20; i++)
            {
                IpcResponse response = await transport.RequestAsync(
                    new IpcRequest { Id = i, Method = IpcMethods.Status, Protocol = IpcProtocol.Version });
                Assert.True(response.Ok, $"request {i} after {clock.Elapsed}");
            }
        }
        finally
        {
            foreach (MultiLANServiceHost host in hosts) await host.DisposeAsync();
        }
    }
}
