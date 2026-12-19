using MultiLAN.Core.Wfp;
using Xunit;

namespace MultiLAN.Core.Tests;

public sealed class WfpFlowRedirectTableTests
{
    private static WfpFlowKey Key(int localPort = 50000, string remote = "203.0.113.8", int remotePort = 443) => new()
    {
        AddressFamily = WfpAddressFamily.IPv4,
        Protocol = WfpTransportProtocol.Tcp,
        LocalAddress = "192.0.2.10",
        LocalPort = localPort,
        RemoteAddress = remote,
        RemotePort = remotePort,
    };

    private static WfpOriginalDestination Dest(string address = "203.0.113.8", int port = 443) =>
        new() { Address = address, Port = port };

    [Fact]
    public void RegisteredDestinationResolvesOnce()
    {
        var table = new WfpFlowRedirectTable();
        table.Register(Key(), Guid.NewGuid(), Dest());

        WfpOriginalDestination? first = table.Resolve(Key());
        Assert.NotNull(first);
        Assert.Equal("203.0.113.8", first!.Address);
        Assert.Equal(443, first.Port);

        // Consumed: a redirected connection is resolved exactly once.
        Assert.Null(table.Resolve(Key()));
    }

    [Fact]
    public void UnknownFlowResolvesToNull()
    {
        var table = new WfpFlowRedirectTable();
        Assert.Null(table.Resolve(Key()));
    }

    [Fact]
    public void GetFlowIdReturnsIssuedIdAndPeeksWithoutConsuming()
    {
        var table = new WfpFlowRedirectTable();
        var flowId = Guid.NewGuid();
        table.Register(Key(), flowId, Dest());

        Assert.Equal(flowId, table.GetFlowId(Key()));
        // Peek must not consume: the destination is still resolvable afterwards.
        Assert.Equal(flowId, table.GetFlowId(Key()));
        Assert.NotNull(table.Resolve(Key()));

        Assert.Null(table.GetFlowId(Key()));          // consumed by Resolve
        Assert.Null(table.GetFlowId(Key(localPort: 9))); // unknown flow
    }

    [Fact]
    public void GetFlowIdFailsOpenWhenExpired()
    {
        var time = new ManualTimeProvider();
        var table = new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Ttl = TimeSpan.FromSeconds(30) }, time);
        table.Register(Key(), Guid.NewGuid(), Dest());

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(table.GetFlowId(Key()));
    }

    [Fact]
    public void FlowKeyNormalizesEquivalentAddresses()
    {
        var table = new WfpFlowRedirectTable();

        WfpFlowKey expanded = WfpFlowKey.From(FlowWith(remote: "2001:0db8:0000:0000:0000:0000:0000:0008"));
        WfpFlowKey compressed = WfpFlowKey.From(FlowWith(remote: "2001:DB8::8"));

        // Same logical tuple, differently written IPv6 literal (expanded vs compressed, cased) —
        // WfpFlowKey.From canonicalizes both to the same IPAddress, so they are the same key.
        Assert.Equal(expanded, compressed);

        table.Register(expanded, Guid.NewGuid(), Dest());
        Assert.NotNull(table.Resolve(compressed));
    }

    private static WfpFlow FlowWith(string remote) => new()
    {
        AddressFamily = WfpAddressFamily.IPv6,
        Protocol = WfpTransportProtocol.Tcp,
        LocalAddress = "fe80::1",
        LocalPort = 50000,
        RemoteAddress = remote,
        RemotePort = 443,
        ProcessId = 42,
        ProcessPath = @"C:\Apps\Browser.exe",
    };

    [Fact]
    public void ExpiredRecordFailsOpen()
    {
        var time = new ManualTimeProvider();
        var table = new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Ttl = TimeSpan.FromSeconds(30) }, time);
        table.Register(Key(), Guid.NewGuid(), Dest());

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Null(table.Resolve(Key()));
    }

    [Fact]
    public void RecordResolvesJustBeforeExpiry()
    {
        var time = new ManualTimeProvider();
        var table = new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Ttl = TimeSpan.FromSeconds(30) }, time);
        table.Register(Key(), Guid.NewGuid(), Dest());

        time.Advance(TimeSpan.FromSeconds(29));
        Assert.NotNull(table.Resolve(Key()));
    }

    [Fact]
    public void RemoveDropsRecordWithoutConsuming()
    {
        var table = new WfpFlowRedirectTable();
        table.Register(Key(), Guid.NewGuid(), Dest());

        Assert.True(table.Remove(Key()));
        Assert.Null(table.Resolve(Key()));
        Assert.False(table.Remove(Key()));
    }

    [Fact]
    public void CapacityIsBoundedAndNewestFlowSurvives()
    {
        var time = new ManualTimeProvider();
        var table = new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Capacity = 3, Ttl = TimeSpan.FromMinutes(5) }, time);

        for (int i = 0; i < 10; i++)
        {
            table.Register(Key(localPort: 50000 + i), Guid.NewGuid(), Dest(port: 1000 + i));
            time.Advance(TimeSpan.FromMilliseconds(1));
        }

        Assert.True(table.Count <= 3);
        // The most recently registered flow must still be retained (newest wins over oldest).
        WfpOriginalDestination? newest = table.Resolve(Key(localPort: 50009));
        Assert.NotNull(newest);
        Assert.Equal(1009, newest!.Port);
    }

    [Fact]
    public void PurgeExpiredRemovesOnlyStaleRecords()
    {
        var time = new ManualTimeProvider();
        var table = new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Ttl = TimeSpan.FromSeconds(30) }, time);
        table.Register(Key(localPort: 1), Guid.NewGuid(), Dest());
        time.Advance(TimeSpan.FromSeconds(31));
        table.Register(Key(localPort: 2), Guid.NewGuid(), Dest());

        int purged = table.PurgeExpired();
        Assert.Equal(1, purged);
        Assert.Null(table.Resolve(Key(localPort: 1)));
        Assert.NotNull(table.Resolve(Key(localPort: 2)));
    }

    [Fact]
    public void InvalidOptionsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Capacity = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Ttl = TimeSpan.Zero }));
    }

    [Fact]
    public async Task ConcurrentRegisterAndResolveStaysBoundedAndConsistent()
    {
        var table = new WfpFlowRedirectTable(new WfpFlowRedirectTableOptions { Capacity = 256, Ttl = TimeSpan.FromMinutes(5) });
        var tasks = new List<Task>();
        for (int t = 0; t < 8; t++)
        {
            int baseline = t * 1000;
            tasks.Add(Task.Run(() =>
            {
                for (int i = 0; i < 500; i++)
                {
                    WfpFlowKey key = Key(localPort: baseline + i);
                    table.Register(key, Guid.NewGuid(), Dest(port: baseline + i));
                    table.Resolve(key);
                }
            }));
        }

        await Task.WhenAll(tasks);
        Assert.True(table.Count <= 256);
    }
}
