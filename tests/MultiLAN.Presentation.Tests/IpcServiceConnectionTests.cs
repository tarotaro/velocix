using System.Text.Json;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// State-mapping tests for the Phase 4 IPC service connection: every branch of the GUI
/// error contract (unavailable / access denied / service error / protocol mismatch /
/// cancellation) driven through a scripted <see cref="IIpcTransport"/> — no real pipe or
/// service needed.
/// </summary>
public class IpcServiceConnectionTests
{
    private static EngineStatistics SampleStats(long sent = 1024) => new()
    {
        GeneratedAtUtc = DateTimeOffset.UtcNow,
        Strategy = "LeastConnections",
        PerNic = Array.Empty<NicStatistics>(),
        TotalConnections = 1,
        Pending = 0,
        Established = 1,
        Closed = 0,
        Failed = 0,
        Cancelled = 0,
        TotalBytesSent = sent,
        TotalBytesReceived = 0,
        AverageConnectLatency = null,
        MaxConnectLatency = null,
        Failures = Array.Empty<ConnectionFailureInfo>(),
    };

    private static IpcResponse OkResult(int id, object result) => IpcResponse.Success(id, result);

    private static IpcStatusResult RunningStatus() => new()
    {
        State = IpcServiceState.Running,
        Version = "1.0.0.0",
        UptimeSeconds = 5,
        AccelerationActive = false,
        CandidateNicCount = 2,
    };

    private static IpcNicListResult NicList() => new()
    {
        Nics = new[]
        {
            new IpcNicInfo { Name = "eth0", Description = "Intel 2.5G", IsCandidate = true },
            new IpcNicInfo { Name = "vEthernet", Description = "Hyper-V", IsCandidate = false, IsVirtual = true, ExclusionReason = "virtual adapter" },
        },
    };

    /// <summary>Scripted transport: returns queued responses or throws the queued exception.</summary>
    private sealed class FakeTransport : IIpcTransport
    {
        private readonly Queue<Func<IpcResponse>> _script = new();
        public List<IpcRequest> Requests { get; } = new();

        /// <summary>
        /// Optional always-on responder used INSTEAD of the scripted queue, for fakes that
        /// keep serving like a real started service (a fixed script that runs out mid-test
        /// would make the client correctly report Unavailable again — scheduling-dependent).
        /// </summary>
        public Func<IpcRequest, IpcResponse>? Responder { get; set; }

        /// <summary>
        /// Responder for the VELO-31 proxy.* methods. Proxy requests are kept out of
        /// <see cref="Requests"/>/the scripted queue (recorded in <see cref="ProxyRequests"/>)
        /// so the Phase 4 read-path scripts stay exact. Default: answer UnknownMethod, i.e.
        /// behave like a pre-VELO-31 service.
        /// </summary>
        public Func<IpcRequest, IpcResponse>? ProxyResponder { get; set; }
        public List<IpcRequest> ProxyRequests { get; } = new();

        public FakeTransport Enqueue(Func<IpcResponse> step) { _script.Enqueue(step); return this; }
        public FakeTransport EnqueueOk(object result) => Enqueue(() => OkResult(Requests.Count + 1, result));
        public FakeTransport EnqueueThrow(Exception ex) => Enqueue(() => throw ex);

        public Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
        {
            if (request.Method is { } m && m.StartsWith("proxy.", StringComparison.Ordinal))
            {
                ProxyRequests.Add(request);
                return Task.FromResult(ProxyResponder?.Invoke(request)
                    ?? IpcResponse.Failure(request.Id, IpcErrorCode.UnknownMethod, $"Unknown method '{m}'."));
            }
            if (request.Method == IpcMethods.EngineStrategy) // like a service older than VELO-294; not part of the scripts
                return Task.FromResult(IpcResponse.Failure(request.Id, IpcErrorCode.UnknownMethod, "Unknown method."));
            Requests.Add(request);
            if (Responder is { } responder)
                return Task.FromResult(responder(request));
            if (_script.Count == 0)
                throw new InvalidOperationException("FakeTransport script exhausted.");
            return Task.FromResult(_script.Dequeue()());
        }
    }

    [Fact]
    public async Task Connect_Success_PushesConnectingThenConnectedWithStatistics()
    {
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats(2048));
        await using var connection = new IpcServiceConnection(transport: transport);

        List<ServiceSnapshot> pushed = new();
        connection.SnapshotChanged += (_, s) => pushed.Add(s);

        await connection.ConnectAsync();

        Assert.Equal(2, pushed.Count);
        Assert.Equal(ServiceAvailability.Connecting, pushed[0].Availability);
        Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);
        Assert.NotNull(connection.Current.Statistics);
        Assert.Equal(2048, connection.Current.Statistics!.TotalBytesSent);
        Assert.Equal(5, connection.Current.ServiceUptimeSeconds);
        Assert.True(connection.Current.HasLiveStatistics);

        // One request per method, correct names, current protocol version, correlation ids.
        Assert.Equal(3, transport.Requests.Count);
        Assert.Equal(new[] { "status", "nics", "statistics" }, transport.Requests.Select(r => r.Method));
        Assert.All(transport.Requests, r => Assert.Equal(IpcProtocol.Version, r.Protocol));
        Assert.Equal(new[] { 1, 2, 3 }, transport.Requests.Select(r => r.Id));
    }

    [Fact]
    public async Task Connect_Success_ExposesServiceNicList()
    {
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats());
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.NotNull(connection.ServiceNicList);
        Assert.Equal(2, connection.ServiceNicList!.Count);
        Assert.Equal("eth0", connection.ServiceNicList![0].Name);
    }

    [Fact]
    public async Task Connect_TransportFailure_MapsToUnavailable()
    {
        var transport = new FakeTransport()
            .EnqueueThrow(new TimeoutException("Timed out connecting to service pipe 'MultiLAN.Ipc.v1'"));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.Equal(ServiceAvailability.Unavailable, connection.Current.Availability);
        Assert.Contains("Service unreachable", connection.Current.Detail);
        Assert.Null(connection.Current.Statistics);
    }

    [Fact]
    public async Task Connect_AccessDenied_MapsToErrorWithPermissionHint()
    {
        var transport = new FakeTransport()
            .EnqueueThrow(new UnauthorizedAccessException("Access to the pipe is denied."));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.Equal(ServiceAvailability.Error, connection.Current.Availability);
        Assert.Contains("insufficient permissions", connection.Current.Detail);
    }

    [Fact]
    public async Task Connect_ErrorResponse_MapsToErrorWithCode()
    {
        var transport = new FakeTransport()
            .Enqueue(() => IpcResponse.Failure(1, IpcErrorCode.UnknownMethod, "Unknown method 'shutdown'."));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.Equal(ServiceAvailability.Error, connection.Current.Availability);
        Assert.Contains("UnknownMethod", connection.Current.Detail);
    }

    [Fact]
    public async Task Connect_ProtocolMismatchOnResponse_MapsToError()
    {
        var stale = new IpcResponse { Id = 1, Ok = true, Protocol = 99, Result = JsonSerializer.SerializeToElement(RunningStatus()) };
        var transport = new FakeTransport().Enqueue(() => stale);
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.Equal(ServiceAvailability.Error, connection.Current.Availability);
        Assert.Contains("ProtocolMismatch", connection.Current.Detail);
    }

    [Fact]
    public async Task Connect_CallerCancellation_PropagatesAndLeavesSnapshotUntouched()
    {
        var transport = new FakeTransport().EnqueueThrow(new OperationCanceledException());
        await using var connection = new IpcServiceConnection(transport: transport);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => connection.ConnectAsync(cts.Token));

        // The initial Connecting push is allowed, but no failure snapshot replaces it.
        Assert.Equal(ServiceAvailability.Connecting, connection.Current.Availability);
    }

    [Fact]
    public async Task Refresh_AfterServiceDisappears_MapsToUnavailable()
    {
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats())
            .EnqueueThrow(new IOException("pipe closed"));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();
        Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);

        await connection.RefreshAsync(); // status now fails: pipe gone

        Assert.Equal(ServiceAvailability.Unavailable, connection.Current.Availability);
        Assert.Null(connection.Current.Statistics);
    }

    [Fact]
    public async Task Refresh_RefetchesNicList_SoHealthAndSelectionStayLive()
    {
        // VELO-56: the NIC list carries per-NIC health (disconnect/recovery) and the current
        // NIC selection, so every refresh re-fetches it — a cached list would freeze both.
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats())
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats(99));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();
        await connection.RefreshAsync();

        Assert.Equal(6, transport.Requests.Count);
        Assert.Equal(new[] { "status", "nics", "statistics", "status", "nics", "statistics" },
            transport.Requests.Select(r => r.Method));
        Assert.Equal(99, connection.Current.Statistics!.TotalBytesSent);
    }

    [Fact]
    public async Task StartPolling_PicksUpServiceThatStartsLater()
    {
        // The fake service is DOWN for its very first status request (transport timeout),
        // then serves EVERY later request forever — exactly like a service that has
        // started. The earlier fixed-script version let the queue run out right after
        // the service "came up"; the next poll then correctly mapped the transport
        // failure back to Unavailable (see Refresh_AfterServiceDisappears), so
        // Connected existed only for the ~20 ms between two polls and the outcome
        // depended on thread scheduling (deterministic failure on Windows CI).
        int statusAttempts = 0;
        var transport = new FakeTransport
        {
            Responder = request =>
            {
                if (request.Method == IpcMethods.Status && Interlocked.Increment(ref statusAttempts) == 1)
                    throw new TimeoutException("not running yet");

                return request.Method switch
                {
                    IpcMethods.Status => OkResult(request.Id, RunningStatus()),
                    IpcMethods.Nics => OkResult(request.Id, NicList()),
                    IpcMethods.Statistics => OkResult(request.Id, SampleStats()),
                    _ => throw new InvalidOperationException($"Unexpected method '{request.Method}'."),
                };
            },
        };
        await using var connection = new IpcServiceConnection(
            new IpcServiceConnectionOptions { PollInterval = TimeSpan.FromMilliseconds(20) },
            transport);

        connection.StartPolling();
        try
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (connection.Current.Availability != ServiceAvailability.Connected && DateTime.UtcNow < deadline)
                await Task.Delay(20);

            Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);

            // And it must STAY connected while the service keeps serving: after several
            // more polling cycles the snapshot is still Connected. No scheduling window
            // is involved in this second assertion.
            await Task.Delay(150);
            Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);
        }
        finally
        {
            await connection.StopPollingAsync();
        }
    }

    [Fact]
    public async Task PollInterval_Change_TakesEffectWithoutWaitingForTheOldInterval()
    {
        using var polled = new SemaphoreSlim(0);
        var transport = new FakeTransport
        {
            Responder = _ =>
            {
                polled.Release();
                throw new TimeoutException("not running");
            },
        };
        await using var connection = new IpcServiceConnection(
            new IpcServiceConnectionOptions { PollInterval = TimeSpan.FromHours(1) }, transport);
        connection.StartPolling();

        connection.PollInterval = TimeSpan.FromMilliseconds(20);

        for (int i = 0; i < 3; i++) // more than the single wake-up: the new interval is in use
            Assert.True(await polled.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Throws<ArgumentOutOfRangeException>(() => connection.PollInterval = TimeSpan.Zero);
    }

    [Fact]
    public async Task ProcessUsage_IsPassedOn_AndNullFromAnOlderService()
    {
        var usage = new IpcProcessUsage
        {
            ProcessId = 7, CpuTimeMilliseconds = 1.5, ClockMilliseconds = 2.5, ProcessorCount = 4, WorkingSetBytes = 1024,
        };
        IpcStatusResult status = RunningStatus();
        var transport = new FakeTransport()
            .EnqueueOk(new IpcStatusResult
            {
                State = status.State, Version = status.Version, UptimeSeconds = status.UptimeSeconds,
                AccelerationActive = status.AccelerationActive, CandidateNicCount = status.CandidateNicCount, Process = usage,
            })
            .EnqueueOk(NicList()).EnqueueOk(SampleStats());
        await using var connection = new IpcServiceConnection(transport: transport);
        await connection.ConnectAsync();
        Assert.Equivalent(usage, connection.Current.ProcessUsage);

        await using var old = new IpcServiceConnection(
            transport: new FakeTransport().EnqueueOk(RunningStatus()).EnqueueOk(NicList()).EnqueueOk(SampleStats()));
        await old.ConnectAsync();
        Assert.Equal(ServiceAvailability.Connected, old.Current.Availability);
        Assert.Null(old.Current.ProcessUsage);
    }

    [Fact]
    public async Task Dispose_StopsPolling_AndLaterConnectThrows()
    {
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats());
        var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();
        connection.StartPolling();
        await connection.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => connection.ConnectAsync());
        await connection.StopPollingAsync(); // idempotent, must not throw
    }

    // ---- VELO-31 proxy control ----------------------------------------------------------------

    private static IpcProxyStatusResult ProxyStatus(IpcProxyState state, int port = 18080) => new()
    {
        State = state,
        Enabled = state != IpcProxyState.Disabled,
        Port = port,
        ListenEndPoint = state == IpcProxyState.Running ? $"127.0.0.1:{port}" : null,
    };

    private static FakeTransport ServingTransport(Func<IpcRequest, IpcResponse> proxy)
        => new()
        {
            Responder = r => r.Method switch
            {
                "status" => OkResult(r.Id, RunningStatus()),
                "nics" => OkResult(r.Id, NicList()),
                _ => OkResult(r.Id, SampleStats()),
            },
            ProxyResponder = proxy,
        };

    [Fact]
    public async Task Connect_OlderServiceWithoutProxyMethods_StaysConnected_ProxyUnsupported()
    {
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats());
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);
        Assert.False(connection.Current.ProxyControlSupported);
        Assert.Null(connection.Current.Proxy);
        Assert.Equal("proxy.status", Assert.Single(transport.ProxyRequests).Method);
    }

    [Fact]
    public async Task Connect_NewService_ExposesProxyStatus()
    {
        var transport = ServingTransport(r => OkResult(r.Id, ProxyStatus(IpcProxyState.Running)));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();

        Assert.True(connection.Current.ProxyControlSupported);
        Assert.Equal(IpcProxyState.Running, connection.Current.Proxy!.State);
        Assert.Equal("127.0.0.1:18080", connection.Current.Proxy.ListenEndPoint);
    }

    [Fact]
    public async Task StartProxy_SendsConsentAndPort_ThenRefreshes()
    {
        IpcProxyState state = IpcProxyState.Disabled;
        var transport = ServingTransport(r =>
        {
            if (r.Method == "proxy.start") state = IpcProxyState.Running;
            return OkResult(r.Id, ProxyStatus(state, 19090));
        });
        await using var connection = new IpcServiceConnection(transport: transport);
        await connection.ConnectAsync();

        ProxyCommandResult result = await connection.StartProxyAsync(19090);

        Assert.True(result.Success);
        Assert.Equal(IpcProxyState.Running, result.Status!.State);
        IpcRequest start = Assert.Single(transport.ProxyRequests, r => r.Method == "proxy.start");
        IpcProxyStartParams sent = start.Params!.Value.Deserialize<IpcProxyStartParams>(IpcJson.Options)!;
        Assert.True(sent.UserConsent);
        Assert.Equal(19090, sent.Port);
        // The dashboard snapshot was refreshed with the new proxy state.
        Assert.Equal(IpcProxyState.Running, connection.Current.Proxy!.State);
    }

    [Fact]
    public async Task StartProxy_ServiceError_IsReturnedNotThrown()
    {
        var transport = ServingTransport(r => r.Method == "proxy.start"
            ? IpcResponse.Failure(r.Id, IpcErrorCode.OperationFailed, "cannot listen on loopback port 18080: in use")
            : OkResult(r.Id, ProxyStatus(IpcProxyState.Disabled)));
        await using var connection = new IpcServiceConnection(transport: transport);
        await connection.ConnectAsync();

        ProxyCommandResult result = await connection.StartProxyAsync(18080);

        Assert.False(result.Success);
        Assert.Equal(IpcErrorCode.OperationFailed, result.ErrorCode);
        Assert.Contains("in use", result.Error);
        Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);
    }

    [Fact]
    public async Task StopProxy_Unreachable_IsReturnedNotThrown()
    {
        var transport = new FakeTransport
        {
            Responder = _ => throw new TimeoutException("pipe connect timed out"),
            ProxyResponder = _ => throw new TimeoutException("pipe connect timed out"),
        };
        await using var connection = new IpcServiceConnection(transport: transport);

        ProxyCommandResult result = await connection.StopProxyAsync();

        Assert.False(result.Success);
        Assert.Contains("unreachable", result.Error);
        Assert.Equal(ServiceAvailability.Unavailable, connection.Current.Availability);
    }

    /// <summary>
    /// VELO-291 review P2 (round 4): an observation that read "Running" and then stalled on its
    /// last read (the app-rules fetch) must NOT republish its stale snapshot over a proxy stop
    /// that published "Disabled" while it was mid-flight. Pre-fix the stale push overwrote the
    /// stop's Disabled state, so an apply's live running-state re-check saw a Running that no
    /// longer existed and pointed WinINET at the stopped listener.
    ///
    /// Ordering is deterministic (no sleeps): the test awaits the stale observation's stall
    /// signal BEFORE issuing the stop, so the stop provably completes first; the stale push then
    /// must be discarded by the observation-sequence guard.
    /// </summary>
    [Fact]
    public async Task StaleRefresh_CompletingAfterProxyStop_DoesNotRepublishRunning()
    {
        var transport = new StaleObservationTransport();
        await using var connection = new IpcServiceConnection(transport: transport);

        // Observation 1: connect publishes Connected with the proxy Running (rules cached at r1).
        await connection.ConnectAsync();
        Assert.Equal(ServiceAvailability.Connected, connection.Current.Availability);
        Assert.Equal(IpcProxyState.Running, connection.Current.Proxy?.State);

        // A new rules revision forces the next observation to re-fetch the app rules.
        transport.RulesRevision = "r2";

        // Observation 2: a stale refresh reads proxy.status as Running, then stalls on its last
        // read (the app-rules fetch #2) — exactly Codex-win's "polling waits on the app-rules
        // response" window.
        Task stale = connection.RefreshAsync();
        await transport.StaleRulesRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // The stop runs while the stale observation is mid-flight and publishes Disabled
        // (observation 3; its own rules fetch answers immediately).
        ProxyCommandResult stop = await connection.StopProxyAsync();
        Assert.True(stop.Success);
        Assert.Equal(new[] { IpcMethods.ProxyStop }, transport.ProxyCommands);
        Assert.Equal(IpcProxyState.Disabled, connection.Current.Proxy?.State);

        // Count anything published after the stop; the stale push must be discarded.
        int publishes = 0;
        void OnSnapshotChanged(object? sender, ServiceSnapshot snapshot) => publishes++;
        connection.SnapshotChanged += OnSnapshotChanged;

        transport.RulesStallRelease.TrySetResult();
        await stale.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(IpcProxyState.Disabled, connection.Current.Proxy?.State);
        Assert.Equal(0, publishes);

        connection.SnapshotChanged -= OnSnapshotChanged;
    }
}
