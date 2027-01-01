using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Services;
using Xunit;

namespace MultiLAN.Presentation.Tests;

/// <summary>
/// VELO-291 tray stop-only coordinator: the service-side stop goes through the existing
/// stop IPC path (never the start path, so a stale snapshot or a rapid second click can
/// never turn a stop into a start), the Windows (WinINET) restore is always attempted,
/// and a run is only "succeeded" when neither side failed.
/// </summary>
public sealed class AccelerationStopCoordinatorTests
{
    /// <summary>Records proxy-control commands; returns scripted results, optionally gated for re-entrancy tests.</summary>
    private sealed class FakeProxyControl : IProxyControlConnection
    {
        public List<int> StartedPorts { get; } = new();
        public int StopCount { get; private set; }
        public ProxyCommandResult? NextStopResult { get; set; }

        /// <summary>When set, StopProxyAsync does not complete until the test completes this gate.</summary>
        public TaskCompletionSource<ProxyCommandResult>? StopGate { get; set; }

        public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
        {
            // Tripwire: the stop path must never start the proxy. Recorded (not thrown) so a
            // violation fails the assertion with a clear message instead of an exception.
            StartedPorts.Add(port);
            return Task.FromResult(ProxyCommandResult.Ok(ProxyStatus(IpcProxyState.Running)));
        }

        public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
        {
            StopCount++;
            return StopGate is { } gate ? gate.Task : Task.FromResult(NextStopResult ?? ProxyCommandResult.Ok(ProxyStatus()));
        }

        private static IpcProxyStatusResult ProxyStatus(IpcProxyState state = IpcProxyState.Disabled) => new()
        {
            State = state,
            Enabled = state != IpcProxyState.Disabled,
            Port = 18080,
            ListenEndPoint = state == IpcProxyState.Running ? "127.0.0.1:18080" : null,
        };
    }

    /// <summary>Records WinINET restores; GetStatus/Enable are tripwires the coordinator must never call.</summary>
    private sealed class FakeSystemProxy : ISystemProxyControl
    {
        public int DisableCount { get; private set; }
        public SystemProxyRestoreResult NextRestore { get; set; } =
            new(SystemProxyRestoreOutcome.NothingToRestore, null, null, string.Empty);

        public bool IsSupported => true;

        public SystemProxyStatus GetStatus() => throw new NotSupportedException("The stop path must not read the system proxy status.");

        public SystemProxyApplyResult Enable(string proxyServer, bool userConsent) =>
            throw new NotSupportedException("The stop path must never enable the system proxy.");

        public SystemProxyRestoreResult Disable()
        {
            DisableCount++;
            return NextRestore;
        }
    }

    private static ServiceSnapshot ConnectedSnapshot(bool proxyControlSupported = true) => new()
    {
        Availability = ServiceAvailability.Connected,
        // Deliberately reports the proxy as NOT running: a stale "already stopped" snapshot
        // must still send the (idempotent) stop while the service is connected.
        IsAccelerationActive = false,
        ProxyControlSupported = proxyControlSupported,
        Proxy = proxyControlSupported ? new IpcProxyStatusResult { State = IpcProxyState.Disabled, Port = 18080 } : null,
    };

    [Fact]
    public async Task Connected_SendsStopOnly_NeverStarts_AndAttemptsRestore()
    {
        var proxyControl = new FakeProxyControl();
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(() => ConnectedSnapshot(), proxyControl, systemProxy);

        AccelerationStopResult result = await coordinator.StopAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(AccelerationStopServiceOutcome.Stopped, result.ServiceStop);
        Assert.Equal(SystemProxyRestoreOutcome.NothingToRestore, result.Restore);
        Assert.False(result.AlreadyRunning);
        Assert.Null(result.Error);
        Assert.Equal(1, proxyControl.StopCount);
        Assert.Empty(proxyControl.StartedPorts); // stop-only: the start path is never touched
        Assert.Equal(1, systemProxy.DisableCount);
    }

    [Fact]
    public async Task Connected_ServiceFailure_IsNotSuccess_ButRestoreIsStillAttempted()
    {
        var proxyControl = new FakeProxyControl
        {
            NextStopResult = ProxyCommandResult.Fail("OperationFailed: the proxy listener did not stop", IpcErrorCode.OperationFailed),
        };
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(() => ConnectedSnapshot(), proxyControl, systemProxy);

        AccelerationStopResult result = await coordinator.StopAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(AccelerationStopServiceOutcome.Failed, result.ServiceStop);
        Assert.Equal("OperationFailed: the proxy listener did not stop", result.Error);
        Assert.Equal(1, proxyControl.StopCount);
        Assert.Empty(proxyControl.StartedPorts);
        Assert.Equal(1, systemProxy.DisableCount); // restore runs even when the stop failed
    }

    /// <summary>
    /// VELO-291 review point ①: an unknown connection state (no snapshot) must never silently
    /// skip the emergency stop — the stop is attempted anyway (it is idempotent), and the
    /// WinINET restore still runs.
    /// </summary>
    [Fact]
    public async Task UnknownConnection_StillAttemptsStop_RestoreIsStillAttempted()
    {
        var proxyControl = new FakeProxyControl();
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(() => null, proxyControl, systemProxy);

        AccelerationStopResult result = await coordinator.StopAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(AccelerationStopServiceOutcome.Stopped, result.ServiceStop);
        Assert.Equal(1, proxyControl.StopCount);
        Assert.Empty(proxyControl.StartedPorts); // stop-only: the start path is never touched
        Assert.Equal(1, systemProxy.DisableCount);
    }

    /// <summary>
    /// VELO-291 review point ①: when the stop cannot be confirmed in an unknown state, the run
    /// reports "stop unconfirmed" (a failure, never a hidden success) and the WinINET restore is
    /// still attempted so the browser is not left pointing at a dead endpoint.
    /// </summary>
    [Fact]
    public async Task UnknownConnection_StopFails_IsReportedAsUnconfirmed_RestoreStillAttempted()
    {
        var proxyControl = new FakeProxyControl
        {
            NextStopResult = ProxyCommandResult.Fail("OperationFailed: the service did not confirm the stop", IpcErrorCode.OperationFailed),
        };
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(() => null, proxyControl, systemProxy);

        AccelerationStopResult result = await coordinator.StopAsync();

        Assert.False(result.Succeeded);
        Assert.Equal(AccelerationStopServiceOutcome.Failed, result.ServiceStop);
        Assert.Equal("OperationFailed: the service did not confirm the stop", result.Error);
        Assert.Equal(1, proxyControl.StopCount);
        Assert.Equal(1, systemProxy.DisableCount); // restore runs even when the stop is unconfirmed
    }

    [Fact]
    public async Task ConnectedButUnsupported_SendsNoStop_RestoreIsStillAttempted()
    {
        var proxyControl = new FakeProxyControl();
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(
            () => ConnectedSnapshot(proxyControlSupported: false), proxyControl, systemProxy);

        AccelerationStopResult result = await coordinator.StopAsync();

        Assert.True(result.Succeeded);
        Assert.Equal(AccelerationStopServiceOutcome.Skipped, result.ServiceStop);
        Assert.Equal(0, proxyControl.StopCount);
        Assert.Empty(proxyControl.StartedPorts);
        Assert.Equal(1, systemProxy.DisableCount);
    }

    [Fact]
    public async Task RestoreFailure_IsNeverSuccess_EvenWhenTheServiceStopSucceeded()
    {
        foreach (SystemProxyRestoreOutcome outcome in new[]
                 {
                     SystemProxyRestoreOutcome.VerifyFailed,
                     SystemProxyRestoreOutcome.Unavailable,
                     SystemProxyRestoreOutcome.Failed,
                 })
        {
            var proxyControl = new FakeProxyControl();
            var systemProxy = new FakeSystemProxy
            {
                NextRestore = new SystemProxyRestoreResult(outcome, null, null, "restore failed"),
            };
            var coordinator = new AccelerationStopCoordinator(() => ConnectedSnapshot(), proxyControl, systemProxy);

            AccelerationStopResult result = await coordinator.StopAsync();

            Assert.False(result.Succeeded);
            Assert.Equal(outcome, result.Restore);
            Assert.Equal("restore failed", result.Error);
            Assert.Equal(1, systemProxy.DisableCount);
        }
    }

    [Fact]
    public async Task ServiceFailureReasonTakesPrecedenceOverRestoreFailure()
    {
        var proxyControl = new FakeProxyControl
        {
            NextStopResult = ProxyCommandResult.Fail("the service said no", IpcErrorCode.InternalError),
        };
        var systemProxy = new FakeSystemProxy
        {
            NextRestore = new SystemProxyRestoreResult(SystemProxyRestoreOutcome.VerifyFailed, null, null, "restore said no"),
        };
        var coordinator = new AccelerationStopCoordinator(() => ConnectedSnapshot(), proxyControl, systemProxy);

        AccelerationStopResult result = await coordinator.StopAsync();

        Assert.False(result.Succeeded);
        Assert.Equal("the service said no", result.Error);
    }

    [Fact]
    public async Task RapidSecondClick_IsADuplicate_NoOp_WithOneStopAndOneRestore()
    {
        var proxyControl = new FakeProxyControl { StopGate = new TaskCompletionSource<ProxyCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously) };
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(() => ConnectedSnapshot(), proxyControl, systemProxy);

        Task<AccelerationStopResult> first = coordinator.StopAsync();
        // The first stop is still in flight (the service has not answered yet).
        Assert.Equal(1, proxyControl.StopCount);

        AccelerationStopResult duplicate = await coordinator.StopAsync();

        Assert.True(duplicate.AlreadyRunning);
        Assert.False(duplicate.Succeeded); // a duplicate is never "succeeded" — the run it duplicates decides
        Assert.Equal(1, proxyControl.StopCount); // at most one stop command per run
        Assert.Equal(0, systemProxy.DisableCount); // neither run finished yet

        proxyControl.StopGate!.SetResult(ProxyCommandResult.Ok(new IpcProxyStatusResult { State = IpcProxyState.Disabled, Port = 18080 }));
        AccelerationStopResult result = await first;

        Assert.True(result.Succeeded);
        Assert.Equal(1, proxyControl.StopCount);
        Assert.Equal(1, systemProxy.DisableCount); // exactly one restore per run
        Assert.Empty(proxyControl.StartedPorts);
    }

    [Fact]
    public async Task AfterCompletion_A_FreshStopRunsAgain()
    {
        var proxyControl = new FakeProxyControl();
        var systemProxy = new FakeSystemProxy();
        var coordinator = new AccelerationStopCoordinator(() => ConnectedSnapshot(), proxyControl, systemProxy);

        AccelerationStopResult first = await coordinator.StopAsync();
        AccelerationStopResult second = await coordinator.StopAsync();

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.False(second.AlreadyRunning); // the in-flight guard is released after each run
        Assert.Equal(2, proxyControl.StopCount);
        Assert.Equal(2, systemProxy.DisableCount);
    }

    [Fact]
    public void Constructor_RejectsNullArguments()
    {
        var proxyControl = new FakeProxyControl();
        var systemProxy = new FakeSystemProxy();

        Assert.Throws<ArgumentNullException>(() => new AccelerationStopCoordinator(null!, proxyControl, systemProxy));
        Assert.Throws<ArgumentNullException>(() => new AccelerationStopCoordinator(() => null, null!, systemProxy));
        Assert.Throws<ArgumentNullException>(() => new AccelerationStopCoordinator(() => null, proxyControl, null!));
    }
}