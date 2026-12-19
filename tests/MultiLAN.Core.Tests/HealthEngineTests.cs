using System.Net;
using System.Net.Sockets;
using MultiLAN.Core.Balancing;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Health;
using MultiLAN.Core.Net;
using Xunit;

namespace MultiLAN.Core.Tests;

/// <summary>
/// Integration tests for NIC health management through <see cref="ConnectionEngine"/>
/// (VELO-15): a stopped/degraded NIC is excluded from <b>new</b> connection selection,
/// established connections are never migrated, a revalidating NIC is probed and rejoins
/// on success, and when every NIC is excluded the deterministic fallback still connects
/// (no starvation). Deterministic failure injection uses <see cref="ScriptedConnector"/>;
/// real loopback sockets carry the successful opens, mirroring the Adaptive engine tests.
/// </summary>
public class HealthEngineTests : IDisposable
{
    private readonly TcpListener _listener;
    private readonly IPEndPoint _remote;

    public HealthEngineTests()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        _remote = new IPEndPoint(IPAddress.Loopback, ((IPEndPoint)_listener.LocalEndpoint).Port);
    }

    public void Dispose() => _listener.Stop();

    private static NicBinding Nic(string name) => new(name, IPAddress.Loopback, 0);
    private static readonly NicBinding A = Nic("NIC-A");
    private static readonly NicBinding B = Nic("NIC-B");

    private static NicHealthObservation Candidate(string name) => new()
    {
        NicName = name,
        IsCandidate = true,
        IsLinkUp = true,
        LinkSpeedBitsPerSecond = 2_500_000_000,
        LocalAddress = "127.0.0.1",
        InterfaceIndex = 0,
    };

    private static NicHealthObservation Excluded(string name) => new()
    {
        NicName = name,
        IsCandidate = false,
        IsLinkUp = false,
        ExclusionReason = "not up (Down)",
    };

    [Fact]
    public async Task HealthTracker_FailedNicIsExcludedFromNewConnections()
    {
        // NIC-A always refuses; NIC-B establishes. After NIC-A accrues the stop threshold
        // of consecutive failures the tracker stops it and the engine no longer plans it
        // for new connections (no wasted attempt), while opens keep succeeding on NIC-B.
        var time = new ManualTimeProvider();
        var tracker = new NicHealthTracker(new NicHealthOptions
        {
            DegradedFailureThreshold = 2,
            StoppedFailureThreshold = 3,
            RejoinCooldown = TimeSpan.FromHours(1), // stays stopped for the whole test
            MaxRejoinCooldown = TimeSpan.FromHours(2),
        }, time);
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });

        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 2 }, connector, health: tracker);

        // Opens 1-2: NIC-A is still Available (below threshold) and gets attempted.
        EngineConnection first = await engine.OpenAsync(_remote);
        EngineConnection second = await engine.OpenAsync(_remote);
        Assert.Equal(ConnectionStatus.Established, first.Statistics.Status);
        Assert.Equal(ConnectionStatus.Established, second.Statistics.Status);
        Assert.Equal(NicHealthState.Degraded, StateOf(tracker, "NIC-A")); // 2 failures → degraded

        int callsBeforeExclusion = connector.Calls.Count(c => c.NicName == "NIC-A");
        Assert.True(callsBeforeExclusion >= 2);

        // Opens 3+: NIC-A is excluded from selection — single attempt, on NIC-B.
        for (int i = 0; i < 3; i++)
        {
            EngineConnection connection = await engine.OpenAsync(_remote);
            Assert.Equal("NIC-B", connection.Statistics.EstablishedNicName);
            Assert.Equal(1, connection.Statistics.ConnectAttempts);
            connection.Close();
        }

        Assert.Equal(callsBeforeExclusion, connector.Calls.Count(c => c.NicName == "NIC-A"));
        first.Close();
        second.Close();
    }

    [Fact]
    public async Task HealthTracker_DegradedNicReprobesAfterCooldown_AndRejoinsOnSuccess()
    {
        // Regression (PR #13 review): a NIC with only transient connect failures must
        // not be excluded permanently. After the rejoin cooldown elapses the degraded
        // NIC becomes probe-eligible again; the probe succeeds and it carries new
        // connections — all without any inventory event.
        var time = new ManualTimeProvider();
        var tracker = new NicHealthTracker(new NicHealthOptions
        {
            DegradedFailureThreshold = 2,
            StoppedFailureThreshold = 4,
            RejoinCooldown = TimeSpan.FromSeconds(30),
            MaxRejoinCooldown = TimeSpan.FromMinutes(2),
        }, time);
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });

        // NIC-A refuses its first two attempts (per-NIC counter), then works.
        var connector = new ScriptedConnector
        {
            Script = (binding, attempt, _) =>
                binding.NicName == "NIC-A" && attempt <= 2 ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 3 }, connector, health: tracker);

        // Open 1: NIC-A attempt 1 refused → NIC-B carries it (A: 1 failure).
        EngineConnection first = await engine.OpenAsync(_remote);
        Assert.Equal("NIC-B", first.Statistics.EstablishedNicName);

        // Open 2: NIC-A attempt 2 refused → 2nd failure → Degraded; NIC-B carries it.
        EngineConnection second = await engine.OpenAsync(_remote);
        Assert.Equal("NIC-B", second.Statistics.EstablishedNicName);
        Assert.Equal(NicHealthState.Degraded, StateOf(tracker, "NIC-A"));
        second.Close();
        first.Close();

        // Degraded is excluded while the cooldown runs ...
        Assert.False(tracker.IsSelectable("NIC-A"));

        // ... then becomes probe-eligible and the probe succeeds: NIC-A rejoins.
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, StateOf(tracker, "NIC-A"));
        Assert.True(tracker.IsSelectable("NIC-A"));

        EngineConnection probed = await engine.OpenAsync(_remote);
        Assert.Equal(ConnectionStatus.Established, probed.Statistics.Status);
        Assert.Equal(NicHealthState.Available, StateOf(tracker, "NIC-A"));
        probed.Close();
    }

    [Fact]
    public async Task HealthTracker_EstablishedConnectionsAreNotMigrated()
    {
        var tracker = new NicHealthTracker(timeProvider: new ManualTimeProvider());
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });

        await using var engine = new ConnectionEngine(new[] { A, B }, null, health: tracker);

        EngineConnection established = await engine.OpenAsync(_remote);
        Assert.Equal("NIC-A", established.Statistics.EstablishedNicName); // least-active tie → first NIC

        // NIC-A goes down (observed link loss) while its connection is established.
        tracker.ObserveInventory(new[] { Excluded("NIC-A"), Candidate("NIC-B") });
        Assert.Equal(NicHealthState.Stopped, StateOf(tracker, "NIC-A"));

        // The established connection keeps its NIC and stays usable ...
        byte[] payload = new byte[1024];
        int sent = await established.SendAsync(payload);
        Assert.Equal(payload.Length, sent);
        Assert.Equal(ConnectionStatus.Established, established.Statistics.Status);
        Assert.Equal("NIC-A", established.Binding.NicName);

        // ... while new connections go to the healthy NIC only.
        EngineConnection next = await engine.OpenAsync(_remote);
        Assert.Equal("NIC-B", next.Statistics.EstablishedNicName);

        established.Close();
        next.Close();
    }

    [Fact]
    public async Task HealthTracker_AllNicsExcluded_FallbackStillConnects()
    {
        // Every NIC is excluded by the tracker (e.g. all links down, or stale state):
        // the engine must fall back deterministically instead of starving connections.
        var tracker = new NicHealthTracker(new NicHealthOptions
            {
                RejoinCooldown = TimeSpan.FromHours(1),
                MaxRejoinCooldown = TimeSpan.FromHours(2),
            },
            new ManualTimeProvider());
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });
        tracker.ObserveInventory(new[] { Excluded("NIC-A"), Excluded("NIC-B") });
        Assert.False(tracker.IsSelectable("NIC-A"));
        Assert.False(tracker.IsSelectable("NIC-B"));

        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 3 }, connector, health: tracker);

        EngineConnection connection = await engine.OpenAsync(_remote);
        Assert.Equal(ConnectionStatus.Established, connection.Statistics.Status);
        Assert.Equal("NIC-B", connection.Statistics.EstablishedNicName); // fallback retried past NIC-A
        Assert.Equal(2, connection.Statistics.ConnectAttempts);
        connection.Close();
    }

    [Fact]
    public async Task NoHealthTracker_FailedNicKeepsBeingAttempted_BackwardCompatible()
    {
        // Without a tracker the pre-VELO-15 behaviour is unchanged: a failing NIC is
        // still attempted (retries prefer other NICs, but nothing is excluded).
        var connector = new ScriptedConnector
        {
            Script = (binding, _, _) => binding.NicName == "NIC-A" ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 2 }, connector);

        for (int i = 0; i < 3; i++)
        {
            EngineConnection connection = await engine.OpenAsync(_remote);
            Assert.Equal(ConnectionStatus.Established, connection.Statistics.Status);
            connection.Close();
        }

        Assert.Equal(3, connector.Calls.Count(c => c.NicName == "NIC-A")); // never excluded
    }

    [Fact]
    public async Task HealthTracker_RevalidatingNicIsProbedAndRejoinsOnSuccess()
    {
        var time = new ManualTimeProvider();
        var tracker = new NicHealthTracker(new NicHealthOptions
        {
            DegradedFailureThreshold = 1,
            StoppedFailureThreshold = 1,
            RejoinCooldown = TimeSpan.FromSeconds(30),
        }, time);
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });

        // NIC-A refuses its first attempt only, then works (cable re-seated, link back).
        var connector = new ScriptedConnector
        {
            Script = (binding, attempt, _) =>
                binding.NicName == "NIC-A" && attempt == 1 ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 2 }, connector, health: tracker);

        EngineConnection first = await engine.OpenAsync(_remote);
        Assert.Equal(ConnectionStatus.Established, first.Statistics.Status);
        Assert.Equal(NicHealthState.Stopped, StateOf(tracker, "NIC-A")); // 1 failure → stopped
        first.Close();

        // Still cooling down: NIC-A is not selectable.
        Assert.False(tracker.IsSelectable("NIC-A"));

        // Cooldown elapsed: NIC-A becomes a rejoin candidate and the next open probes it.
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(NicHealthState.Revalidating, StateOf(tracker, "NIC-A"));
        Assert.True(tracker.IsSelectable("NIC-A"));

        EngineConnection probed = await engine.OpenAsync(_remote);
        Assert.Equal(ConnectionStatus.Established, probed.Statistics.Status);
        Assert.Contains(connector.Calls, c => c.NicName == "NIC-A" && c.Attempt == 2); // the probe happened
        Assert.Equal(NicHealthState.Available, StateOf(tracker, "NIC-A")); // successful probe → rejoined

        probed.Close();
    }

    [Fact]
    public async Task RoundRobin_SkipsStoppedNicForNewConnections()
    {
        var tracker = new NicHealthTracker(timeProvider: new ManualTimeProvider());
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });
        tracker.ObserveInventory(new[] { Excluded("NIC-A"), Candidate("NIC-B") });

        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.RoundRobin }, connector, health: tracker);

        var opened = new List<EngineConnection>();
        for (int i = 0; i < 4; i++) opened.Add(await engine.OpenAsync(_remote));

        Assert.All(opened, c => Assert.Equal("NIC-B", c.Statistics.EstablishedNicName));
        Assert.DoesNotContain(connector.Calls, c => c.NicName == "NIC-A");
        foreach (EngineConnection c in opened) c.Close();
    }

    [Fact]
    public async Task Adaptive_RespectsHealthExclusion()
    {
        var tracker = new NicHealthTracker(timeProvider: new ManualTimeProvider());
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });
        tracker.ObserveInventory(new[] { Excluded("NIC-A"), Candidate("NIC-B") });

        var connector = new ScriptedConnector();
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { Strategy = LoadBalancingStrategy.Adaptive }, connector, health: tracker);

        var opened = new List<EngineConnection>();
        for (int i = 0; i < 4; i++) opened.Add(await engine.OpenAsync(_remote));

        // The stopped NIC is excluded from the adaptive candidate pool as well.
        Assert.All(opened, c => Assert.Equal("NIC-B", c.Statistics.EstablishedNicName));
        Assert.DoesNotContain(connector.Calls, c => c.NicName == "NIC-A");
        foreach (EngineConnection c in opened) c.Close();
    }

    [Fact]
    public async Task HealthTracker_LinkDownThenUp_RejoinsWithinEngine_RoundTrip()
    {
        // Full lifecycle through the engine: link down stops the NIC, new connections
        // flow to the peer, the cooldown elapses, the probe succeeds and the NIC is
        // trusted again — with real loopback data transfer on the rejoined NIC.
        var time = new ManualTimeProvider();
        var tracker = new NicHealthTracker(new NicHealthOptions
        {
            DegradedFailureThreshold = 1,
            StoppedFailureThreshold = 1,
            RejoinCooldown = TimeSpan.FromSeconds(30),
        }, time);
        tracker.ObserveInventory(new[] { Candidate("NIC-A"), Candidate("NIC-B") });

        var connector = new ScriptedConnector
        {
            Script = (binding, attempt, _) =>
                binding.NicName == "NIC-A" && attempt == 1 ? ScriptedConnector.Refused() : null,
        };
        await using var engine = new ConnectionEngine(new[] { A, B },
            new EngineOptions { MaxConnectAttempts = 2 }, connector, health: tracker);

        EngineConnection first = await engine.OpenAsync(_remote); // A fails once → stopped; B carries it
        Assert.Equal("NIC-B", first.Statistics.EstablishedNicName);
        first.Close();

        time.Advance(TimeSpan.FromSeconds(30)); // cooldown elapses
        EngineConnection probed = await engine.OpenAsync(_remote);
        Assert.Equal(NicHealthState.Available, StateOf(tracker, "NIC-A"));
        probed.Close();

        // The rejoined NIC now carries new connections and real transfer works on it
        // (active counts are level again, so least-connections picks NIC-A — the NIC
        // that just rejoined — and the open establishes on it).
        EngineConnection rejoined = await engine.OpenAsync(_remote);
        Assert.Equal(ConnectionStatus.Established, rejoined.Statistics.Status);
        Assert.Equal("NIC-A", rejoined.Statistics.EstablishedNicName);
        byte[] payload = new byte[4096];
        int sent = await rejoined.SendAsync(payload);
        Assert.Equal(payload.Length, sent);

        rejoined.Close();
    }

    private static NicHealthState StateOf(NicHealthTracker tracker, string nicName)
    {
        NicHealthRecord record = Assert.Single(tracker.Snapshot(), r => r.NicName == nicName);
        return record.State;
    }
}
