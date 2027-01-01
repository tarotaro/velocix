using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services.Ipc;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// Transport for the VELO-291 review round-4 regression tests: serves status/nics/statistics
/// like a running service, answers proxy.status from the mutable <see cref="ProxyState"/>,
/// records proxy commands, and stalls the SECOND apps.rules fetch until the test releases it.
///
/// The apps.rules stall reproduces Codex-win's round-4 scenario deterministically: an
/// observation reads "Running", stalls on its last read (the app-rules fetch), a proxy stop
/// completes and publishes "Disabled", and only then does the stale observation finish and
/// try to push its stale snapshot. The test awaits <see cref="StaleRulesRequested"/> BEFORE
/// issuing the stop, so the stale observation is guaranteed to be mid-flight when the stop
/// runs — no sleeps, no scheduling dependence.
///
/// Apps-rules fetch counting: fetch #1 (the connect's) and every later fetch answer
/// immediately; only fetch #2 (the stale refresh's) stalls. Both tests follow the exact
/// flow connect → flip revision → stale refresh → stop → release, so the stale fetch is
/// always #2.
/// </summary>
internal sealed class StaleObservationTransport : IIpcTransport
{
    private int _appsRulesFetches;

    /// <summary>App-rules revision reported by status; the test flips it to force a re-fetch.</summary>
    public string RulesRevision { get; set; } = "r1";

    /// <summary>Proxy state reported by proxy.status; proxy.stop flips it to Disabled.</summary>
    public IpcProxyState ProxyState { get; set; } = IpcProxyState.Running;

    /// <summary>Proxy commands received, in order (e.g. "proxy.stop").</summary>
    public List<string> ProxyCommands { get; } = new();

    /// <summary>Completed when the stale (second) apps.rules fetch arrives — it is stalled on it from now on.</summary>
    public TaskCompletionSource StaleRulesRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completed by the test to let the stalled apps.rules fetch answer.</summary>
    public TaskCompletionSource RulesStallRelease { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        switch (request.Method)
        {
            case IpcMethods.Status:
                return IpcResponse.Success(request.Id, new IpcStatusResult
                {
                    Version = "22.26.12.2400",
                    State = IpcServiceState.Running,
                    UptimeSeconds = 3600,
                    AccelerationActive = false,
                    CandidateNicCount = 2,
                    AppRulesRevision = RulesRevision,
                });

            case IpcMethods.Nics:
                return IpcResponse.Success(request.Id, new IpcNicListResult
                {
                    Nics = new[]
                    {
                        new IpcNicInfo { Name = "Ethernet", Description = "Intel 2.5G", IsCandidate = true },
                        new IpcNicInfo { Name = "Wi-Fi", Description = "Intel", IsCandidate = true },
                    },
                });

            case IpcMethods.Statistics:
                return IpcResponse.Success(request.Id, SampleStatistics());

            case IpcMethods.ProxyStatus:
                return IpcResponse.Success(request.Id, ProxyStatusResult());

            case IpcMethods.ProxyStart:
                ProxyCommands.Add(IpcMethods.ProxyStart);
                ProxyState = IpcProxyState.Running;
                return IpcResponse.Success(request.Id, ProxyStatusResult());

            case IpcMethods.ProxyStop:
                ProxyCommands.Add(IpcMethods.ProxyStop);
                ProxyState = IpcProxyState.Disabled;
                return IpcResponse.Success(request.Id, ProxyStatusResult());

            case IpcMethods.AppRules:
                int fetch = Interlocked.Increment(ref _appsRulesFetches);
                if (fetch == 2) // the stale observation's fetch — stall until the test releases it
                {
                    StaleRulesRequested.TrySetResult();
                    await RulesStallRelease.Task.ConfigureAwait(false);
                }
                return IpcResponse.Success(request.Id, new IpcAppRulesResult
                {
                    Rules = Array.Empty<AppRouteRule>(),
                    Revision = RulesRevision,
                });

            default:
                return IpcResponse.Failure(request.Id, IpcErrorCode.UnknownMethod, $"Unknown method '{request.Method}'.");
        }
    }

    private IpcProxyStatusResult ProxyStatusResult() => new()
    {
        State = ProxyState,
        Port = 18080,
        Enabled = ProxyState is IpcProxyState.Running or IpcProxyState.WaitingForNics or IpcProxyState.Faulted,
    };

    private static EngineStatistics SampleStatistics() => new()
    {
        GeneratedAtUtc = DateTimeOffset.UtcNow,
        Strategy = "LeastConnections",
        PerNic = Array.Empty<NicStatistics>(),
        TotalConnections = 0,
        Pending = 0,
        Established = 0,
        Closed = 0,
        Failed = 0,
        Cancelled = 0,
        TotalBytesSent = 0,
        TotalBytesReceived = 0,
        AverageConnectLatency = null,
        MaxConnectLatency = null,
        Failures = Array.Empty<ConnectionFailureInfo>(),
    };
}