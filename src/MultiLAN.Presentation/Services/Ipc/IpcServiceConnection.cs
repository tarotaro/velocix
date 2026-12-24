using System.Text.Json;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services.Ipc;

/// <summary>
/// The real <see cref="IServiceConnection"/>: talks to the Phase 4 Windows service over the
/// local IPC pipe and turns its answers into <see cref="ServiceSnapshot"/>s, so the
/// dashboard binds to live service state without any view-model changes (the Phase 3
/// abstraction anticipated exactly this implementation).
///
/// GUI error contract (docs/adr/0004-service-host-and-ipc.md) — every failure becomes an
/// explicit snapshot state, never a crash and never fabricated data:
/// <list type="bullet">
/// <item><b>Service not running / unreachable</b> (connect refused, timeout, broken pipe)
/// → <see cref="ServiceAvailability.Unavailable"/> with the reason in <c>Detail</c>.</item>
/// <item><b>Insufficient permissions</b> (pipe ACL denied — the OS surfaces
/// <see cref="UnauthorizedAccessException"/>) → <see cref="ServiceAvailability.Error"/>.</item>
/// <item><b>Invalid/unknown request, protocol mismatch, server error</b> (error responses
/// from the service) → <see cref="ServiceAvailability.Error"/> with the error code.</item>
/// </list>
///
/// <see cref="ConnectAsync"/> and <see cref="RefreshAsync"/> never throw for service-side
/// problems (only caller cancellation propagates as <see cref="OperationCanceledException"/>),
/// which is what makes the background polling loop safe. Statistics come from the service's
/// real <see cref="EngineStatistics"/> — this class never computes or invents transfer
/// numbers (rates are derived from them by <see cref="Throughput.ThroughputSampler"/>).
/// </summary>
public sealed class IpcServiceConnection : IServiceConnection, IProxyControlConnection, INicSelectionConnection, IAsyncDisposable
{
    private readonly IpcServiceConnectionOptions _options;
    private readonly IIpcTransport _transport;

    private volatile ServiceSnapshot _current;
    private volatile IReadOnlyList<IpcNicInfo>? _serviceNicList;
    private int _requestId;
    private CancellationTokenSource? _pollCts;
    private Task? _pollLoop;
    private volatile bool _disposed;

    public IpcServiceConnection(IpcServiceConnectionOptions? options = null, IIpcTransport? transport = null)
    {
        _options = options ?? new IpcServiceConnectionOptions();
        _transport = transport ?? new NamedPipeIpcTransport(_options);
        _current = ServiceSnapshot.Unavailable("Service not connected.");
    }

    /// <summary>The most recent snapshot (never null; defaults to Unavailable).</summary>
    public ServiceSnapshot Current => _current;

    /// <summary>Raised whenever <see cref="Current"/> is replaced.</summary>
    public event EventHandler<ServiceSnapshot>? SnapshotChanged;

    /// <summary>
    /// NIC inventory as reported by the service on the last successful connect (null until
    /// then). The dashboard's primary NIC list stays the local Core inventory; this is the
    /// service-side view for cross-checking/diagnostics.
    /// </summary>
    public IReadOnlyList<IpcNicInfo>? ServiceNicList => _serviceNicList;

    /// <summary>
    /// Initial connection: pushes <see cref="ServiceAvailability.Connecting"/>, then fetches
    /// status + NIC list + statistics and pushes the resulting Connected snapshot — or maps
    /// the failure onto Unavailable/Error per the contract above. Only caller cancellation
    /// propagates (as <see cref="OperationCanceledException"/>).
    /// </summary>
    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(IpcServiceConnection));

        Push(new ServiceSnapshot
        {
            Availability = ServiceAvailability.Connecting,
            Detail = "Connecting to the MultiLAN service...",
        });

        try
        {
            IpcStatusResult status = await RequestAsync<IpcStatusResult>(IpcMethods.Status, cancellationToken).ConfigureAwait(false);
            IpcNicListResult nics = await RequestAsync<IpcNicListResult>(IpcMethods.Nics, cancellationToken).ConfigureAwait(false);
            EngineStatistics statistics = await RequestAsync<EngineStatistics>(IpcMethods.Statistics, cancellationToken).ConfigureAwait(false);
            (IpcProxyStatusResult? proxy, bool proxySupported) = await TryGetProxyStatusAsync(cancellationToken).ConfigureAwait(false);

            _serviceNicList = nics.Nics;
            Push(Connected(status, statistics, proxy, proxySupported, nics));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // caller cancelled; leave the current snapshot untouched
        }
        catch (Exception ex)
        {
            Push(MapFailure(ex));
        }
    }

    /// <summary>
    /// Re-fetches status + statistics (and the NIC list when not yet loaded) and pushes the
    /// result. Used by the polling loop and by manual refresh. Same never-throw contract as
    /// <see cref="ConnectAsync"/>.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed) return;

        try
        {
            IpcStatusResult status = await RequestAsync<IpcStatusResult>(IpcMethods.Status, cancellationToken).ConfigureAwait(false);

            // VELO-56: re-fetch the NIC list on every refresh (it is a cheap local read on
            // the service), so per-NIC health — link down, cooldown, rejoin — and the current
            // NIC selection reach the dashboard without a reconnect.
            IpcNicListResult nics = await RequestAsync<IpcNicListResult>(IpcMethods.Nics, cancellationToken).ConfigureAwait(false);
            _serviceNicList = nics.Nics;

            EngineStatistics statistics = await RequestAsync<EngineStatistics>(IpcMethods.Statistics, cancellationToken).ConfigureAwait(false);
            (IpcProxyStatusResult? proxy, bool proxySupported) = await TryGetProxyStatusAsync(cancellationToken).ConfigureAwait(false);

            Push(Connected(status, statistics, proxy, proxySupported, nics));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Polling cancelled (stop/dispose): expected, nothing to push.
        }
        catch (Exception ex)
        {
            Push(MapFailure(ex));
        }
    }

    /// <summary>
    /// Starts the background refresh loop (idempotent). Each tick calls
    /// <see cref="RefreshAsync"/>, so a service that starts later is picked up automatically
    /// and a service that stops moves the dashboard to Unavailable/Error explicitly.
    /// </summary>
    public void StartPolling(TimeSpan? interval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, nameof(IpcServiceConnection));

        lock (this)
        {
            if (_pollCts is not null) return; // already polling

            TimeSpan pollInterval = interval ?? _options.PollInterval;
            CancellationTokenSource cts = new();
            _pollCts = cts;

            // Capture the token ONCE: StopPollingAsync disposes the CTS as soon as it
            // cancels it, and touching the (disposed) source afterwards — e.g.
            // cts.Token or cts.IsCancellationRequested from another thread — would throw
            // ObjectDisposedException. A captured CancellationToken stays safe to read
            // and pass along after its source is disposed.
            CancellationToken token = cts.Token;
            _pollLoop = Task.Run(async () =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(pollInterval, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    try
                    {
                        await RefreshAsync(token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // RefreshAsync maps every service-side failure onto a snapshot and
                        // only propagates caller cancellation, which breaks the loop above.
                        // This catch is defense-in-depth for the polling loop only.
                    }
                }
            });
        }
    }

    /// <summary>Stops the background refresh loop (idempotent).</summary>
    public Task StopPollingAsync()
    {
        Task loop;
        lock (this)
        {
            _pollCts?.Cancel();
            loop = _pollLoop!;
            _pollLoop = null;
            _pollCts?.Dispose();
            _pollCts = null;
        }
        return loop ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopPollingAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    // ---- proxy control (VELO-31) ----------------------------------------------------------

    /// <summary>
    /// Asks the service to enable the loopback proxy. Sends <c>userConsent: true</c>, so call
    /// this only after the user explicitly confirmed. Never throws for service-side problems;
    /// on success a fresh snapshot is pushed.
    /// </summary>
    public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
        => ProxyCommandAsync(IpcMethods.ProxyStart, new IpcProxyStartParams { Port = port, UserConsent = true }, cancellationToken);

    /// <summary>Asks the service to disable the proxy (idempotent). Same contract as <see cref="StartProxyAsync"/>.</summary>
    public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
        => ProxyCommandAsync(IpcMethods.ProxyStop, null, cancellationToken);

    private async Task<ProxyCommandResult> ProxyCommandAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        if (_disposed) return ProxyCommandResult.Fail("The service connection is closed.");

        ProxyCommandResult result;
        try
        {
            IpcProxyStatusResult status = await RequestAsync<IpcProxyStatusResult>(method, cancellationToken, parameters).ConfigureAwait(false);
            result = ProxyCommandResult.Ok(status);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IpcServiceException ex)
        {
            result = ProxyCommandResult.Fail(ex.Code == IpcErrorCode.UnknownMethod
                ? "This service version does not support proxy control."
                : $"{ex.Code}: {ex.Message}", ex.Code);
        }
        catch (UnauthorizedAccessException)
        {
            result = ProxyCommandResult.Fail("Access denied: insufficient permissions for the service pipe.");
        }
        catch (Exception ex)
        {
            result = ProxyCommandResult.Fail($"Service unreachable: {ex.Message}");
        }

        // Reflect the new state (or the failure) in the dashboard right away.
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    // ---- NIC selection (VELO-56) ----------------------------------------------------------------

    /// <summary>
    /// Asks the service to select the given candidate NICs (empty = automatic). Sends
    /// <c>userConsent: true</c>, so call this only after the user explicitly applied a
    /// selection. Never throws for service-side problems; on success a fresh snapshot (with
    /// the new selection) is pushed.
    /// </summary>
    public Task<NicSelectionCommandResult> SelectNicsAsync(IReadOnlyList<string> nicNames, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(nicNames);
        return NicSelectionCommandAsync(new IpcNicSelectParams { NicNames = nicNames.Count == 0 ? null : nicNames, UserConsent = true }, cancellationToken);
    }

    private async Task<NicSelectionCommandResult> NicSelectionCommandAsync(IpcNicSelectParams parameters, CancellationToken cancellationToken)
    {
        if (_disposed) return NicSelectionCommandResult.Fail("The service connection is closed.");

        NicSelectionCommandResult result;
        try
        {
            IpcNicSelection selection = await RequestAsync<IpcNicSelection>(IpcMethods.NicsSelect, cancellationToken, parameters).ConfigureAwait(false);
            result = NicSelectionCommandResult.Ok(selection);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IpcServiceException ex)
        {
            result = NicSelectionCommandResult.Fail(ex.Code == IpcErrorCode.UnknownMethod
                ? "This service version does not support NIC selection."
                : $"{ex.Code}: {ex.Message}", ex.Code);
        }
        catch (UnauthorizedAccessException)
        {
            result = NicSelectionCommandResult.Fail("Access denied: insufficient permissions for the service pipe.");
        }
        catch (Exception ex)
        {
            result = NicSelectionCommandResult.Fail($"Service unreachable: {ex.Message}");
        }

        // Reflect the new state (or the failure) in the dashboard right away.
        await RefreshAsync(cancellationToken).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Fetches proxy.status; an older service (UnknownMethod) yields (null, false) instead of
    /// failing the whole refresh. Any other failure propagates like the other reads.
    /// </summary>
    private async Task<(IpcProxyStatusResult?, bool)> TryGetProxyStatusAsync(CancellationToken cancellationToken)
    {
        try
        {
            return (await RequestAsync<IpcProxyStatusResult>(IpcMethods.ProxyStatus, cancellationToken).ConfigureAwait(false), true);
        }
        catch (IpcServiceException ex) when (ex.Code == IpcErrorCode.UnknownMethod)
        {
            return (null, false);
        }
    }

    private static ServiceSnapshot Connected(
        IpcStatusResult status, EngineStatistics statistics, IpcProxyStatusResult? proxy, bool proxySupported,
        IpcNicListResult nics) => new()
    {
        Availability = ServiceAvailability.Connected,
        IsAccelerationActive = status.AccelerationActive,
        Detail = status.Detail,
        Statistics = statistics,
        ServiceUptimeSeconds = status.UptimeSeconds,
        Proxy = proxy,
        ProxyControlSupported = proxySupported,
        // VELO-56: null on services older than the selection field — the GUI then disables the
        // selection controls rather than implying a mode the service does not report.
        NicSelection = nics.Selection,
        ServiceNics = nics.Nics,
    };

    // ---- request helpers ------------------------------------------------------------------

    private async Task<T> RequestAsync<T>(string method, CancellationToken cancellationToken, object? parameters = null)
    {
        IpcRequest request = new()
        {
            Id = Interlocked.Increment(ref _requestId),
            Method = method,
            Protocol = IpcProtocol.Version,
            Params = parameters is null ? null : JsonSerializer.SerializeToElement(parameters, parameters.GetType(), IpcJson.Options),
        };

        IpcResponse response = await _transport.RequestAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.Protocol != IpcProtocol.Version)
        {
            throw new IpcServiceException(IpcErrorCode.ProtocolMismatch,
                $"Service speaks protocol version {response.Protocol}; this GUI speaks {IpcProtocol.Version}.");
        }

        if (!response.Ok)
        {
            if (response.Error is null)
                throw new IpcServiceException(IpcErrorCode.InternalError, "The service returned an empty error.");
            throw new IpcServiceException(response.Error.Code, response.Error.Message);
        }

        if (response.Result is not { } result)
            throw new IpcServiceException(IpcErrorCode.InternalError, "The service returned an empty result.");

        try
        {
            return result.Deserialize<T>(IpcJson.Options)
                ?? throw new IpcServiceException(IpcErrorCode.InternalError, $"Empty '{method}' result.");
        }
        catch (JsonException ex)
        {
            throw new IpcServiceException(IpcErrorCode.InternalError,
                $"Malformed '{method}' result from the service: {ex.Message}");
        }
    }

    /// <summary>Maps a transport/protocol failure onto the explicit GUI error contract.</summary>
    private static ServiceSnapshot MapFailure(Exception ex) => ex switch
    {
        UnauthorizedAccessException => ErrorSnapshot(
            "Access denied: insufficient permissions for the service pipe. " +
            "Check the pipe ACL / run the GUI as the expected user."),
        IpcServiceException ipc => ErrorSnapshot($"Service error ({ipc.Code}): {ipc.Message}"),
        IpcProtocolException protocol => ErrorSnapshot($"Service error ({protocol.Code}): {protocol.Message}"),
        JsonException json => ErrorSnapshot($"Malformed response from the service: {json.Message}"),
        _ => ServiceSnapshot.Unavailable($"Service unreachable: {ex.Message}"),
    };

    private static ServiceSnapshot ErrorSnapshot(string detail) => new()
    {
        Availability = ServiceAvailability.Error,
        IsAccelerationActive = false,
        Detail = detail,
        Statistics = null,
    };

    private void Push(ServiceSnapshot snapshot)
    {
        _current = snapshot;
        SnapshotChanged?.Invoke(this, snapshot);
    }

    private sealed class IpcServiceException : Exception
    {
        public IpcServiceException(IpcErrorCode code, string message) : base(message) => Code = code;

        public IpcErrorCode Code { get; }
    }
}
