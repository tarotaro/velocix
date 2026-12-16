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

        public FakeTransport Enqueue(Func<IpcResponse> step) { _script.Enqueue(step); return this; }
        public FakeTransport EnqueueOk(object result) => Enqueue(() => OkResult(Requests.Count + 1, result));
        public FakeTransport EnqueueThrow(Exception ex) => Enqueue(() => throw ex);

        public Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
        {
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
    public async Task Refresh_WhenNicsAlreadyLoaded_OnlyFetchesStatusAndStatistics()
    {
        var transport = new FakeTransport()
            .EnqueueOk(RunningStatus())
            .EnqueueOk(NicList())
            .EnqueueOk(SampleStats())
            // Second round: NIC list must NOT be requested again.
            .EnqueueOk(RunningStatus())
            .EnqueueOk(SampleStats(99));
        await using var connection = new IpcServiceConnection(transport: transport);

        await connection.ConnectAsync();
        await connection.RefreshAsync();

        Assert.Equal(5, transport.Requests.Count);
        Assert.Equal(new[] { "status", "nics", "statistics", "status", "statistics" },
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
}