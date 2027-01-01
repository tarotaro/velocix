using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Service.Apps;
using MultiLAN.Service.Engine;
using MultiLAN.Service.Logging;
using MultiLAN.Service.Nics;
using MultiLAN.Service.Proxy;
using MultiLAN.Service.Settings;

namespace MultiLAN.Service.Ipc;

/// <summary>
/// Validates and dispatches one parsed <see cref="IpcRequest"/>: the Phase 4 read-only
/// methods (status / nics / statistics), the VELO-31 proxy-control methods
/// (proxy.status / proxy.start / proxy.stop, docs/adr/0011) and the VELO-56 NIC-selection
/// method (nics.select). Pure logic — no transport — so validation and error mapping are
/// unit-testable without pipes.
///
/// Security posture: only known methods exist, the protocol version is gated strictly,
/// provider exceptions are logged with detail but reported to the client as a generic
/// <see cref="IpcErrorCode.InternalError"/>, and request payloads are never logged (the
/// protocol carries no credentials). Write methods are audit-logged (method, outcome and the
/// validated port only) and <c>proxy.start</c> / <c>nics.select</c> require the explicit
/// <see cref="IpcProxyStartParams.UserConsent"/> / <see cref="IpcNicSelectParams.UserConsent"/>
/// flag, as do the methods that save settings (<c>apps.rules.set</c>, <c>engine.strategy.set</c>).
/// The only state they can change is whether the loopback-only proxy listens, which candidate NICs
/// <b>new</b> connections may use and the service's own settings files — never a Windows setting, and established
/// connections are never migrated.
/// </summary>
public sealed class IpcRequestProcessor
{
    private readonly Func<IpcStatusResult> _status;
    private readonly Func<IpcNicListResult> _nics;
    private readonly Func<EngineStatistics> _statistics;
    private readonly IProxyControl? _proxy;
    private readonly INicSelectionControl? _nicSelection;
    private readonly IAppRulesControl? _appRules;
    private readonly IEngineStrategyControl? _engineStrategy;
    private readonly ILogger _logger;

    /// <summary>Lowest proxy port accepted over IPC (privileged ports are refused).</summary>
    public const int MinProxyPort = 1024;

    /// <summary>Most NIC names one <c>nics.select</c> request may carry (sanity bound; real hosts have far fewer).</summary>
    public const int MaxSelectedNics = 64;

    /// <param name="proxy">Proxy control (VELO-31); null = the proxy methods answer <see cref="IpcErrorCode.UnknownMethod"/>.</param>
    /// <param name="nicSelection">NIC-selection control (VELO-56); null = <c>nics.select</c> answers <see cref="IpcErrorCode.UnknownMethod"/>.</param>
    /// <param name="appRules">Per-application rules (VELO-103); null = their methods answer <see cref="IpcErrorCode.UnknownMethod"/>.</param>
    /// <param name="engineStrategy">Saved balancing strategy (VELO-294); null = its methods answer <see cref="IpcErrorCode.UnknownMethod"/>.</param>
    public IpcRequestProcessor(
        Func<IpcStatusResult> status,
        Func<IpcNicListResult> nics,
        Func<EngineStatistics> statistics,
        ILogger logger,
        IProxyControl? proxy = null,
        INicSelectionControl? nicSelection = null,
        IAppRulesControl? appRules = null,
        IEngineStrategyControl? engineStrategy = null)
    {
        _engineStrategy = engineStrategy;
        _appRules = appRules;
        _proxy = proxy;
        _nicSelection = nicSelection;
        _status = status ?? throw new ArgumentNullException(nameof(status));
        _nics = nics ?? throw new ArgumentNullException(nameof(nics));
        _statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Processes one request and always returns a response (never throws).</summary>
    public IpcResponse Process(IpcRequest? request)
        => ProcessAsync(request).GetAwaiter().GetResult();

    /// <summary>Processes one request asynchronously and always returns a response (never throws).</summary>
    public async Task<IpcResponse> ProcessAsync(IpcRequest? request, CancellationToken cancellationToken = default)
    {
        if (request is null)
            return IpcResponse.Failure(0, IpcErrorCode.InvalidRequest, "Request is required.");

        int id = request.Id;

        if (request.Protocol != IpcProtocol.Version)
        {
            _logger.LogWarning("Rejected request {RequestId}: protocol {Requested} != {Supported}",
                id, request.Protocol, IpcProtocol.Version);
            return IpcResponse.Failure(id, IpcErrorCode.ProtocolMismatch,
                $"Server speaks protocol version {IpcProtocol.Version}; client sent {request.Protocol}.");
        }

        if (string.IsNullOrEmpty(request.Method))
            return IpcResponse.Failure(id, IpcErrorCode.InvalidRequest, "Request method is required.");

        bool isProxyMethod = request.Method is IpcMethods.ProxyStatus or IpcMethods.ProxyStart or IpcMethods.ProxyStop;
        if (!IpcMethods.IsKnown(request.Method)
            || (isProxyMethod && _proxy is null)
            || (request.Method == IpcMethods.NicsSelect && _nicSelection is null)
            || (request.Method is IpcMethods.AppRules or IpcMethods.AppRulesSet && _appRules is null)
            || (request.Method is IpcMethods.EngineStrategy or IpcMethods.EngineStrategySet && _engineStrategy is null))
        {
            _logger.LogWarning("Rejected request {RequestId}: unknown method '{Method}'", id, request.Method);
            string supported = "status, nics, statistics";
            if (_proxy is not null) supported += ", proxy.status, proxy.start, proxy.stop";
            if (_nicSelection is not null) supported += ", nics.select";
            if (_appRules is not null) supported += ", apps.rules, apps.rules.set";
            if (_engineStrategy is not null) supported += ", engine.strategy, engine.strategy.set";
            return IpcResponse.Failure(id, IpcErrorCode.UnknownMethod,
                $"Unknown method '{request.Method}'. Supported: {supported}.");
        }

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            IpcResponse response = request.Method switch
            {
                IpcMethods.Status => IpcResponse.Success(id, _status()),
                IpcMethods.Nics => IpcResponse.Success(id, _nics()),
                IpcMethods.Statistics => IpcResponse.Success(id, _statistics()),
                IpcMethods.ProxyStatus => IpcResponse.Success(id, _proxy!.GetStatus()),
                IpcMethods.ProxyStart => await ProxyStartAsync(request, cancellationToken).ConfigureAwait(false),
                IpcMethods.ProxyStop => IpcResponse.Success(id, await _proxy!.StopAsync(cancellationToken).ConfigureAwait(false)),
                IpcMethods.NicsSelect => await NicSelectAsync(request, cancellationToken).ConfigureAwait(false),
                IpcMethods.AppRules => IpcResponse.Success(id, _appRules!.Get()),
                IpcMethods.AppRulesSet => SetAppRules(request),
                IpcMethods.EngineStrategy => IpcResponse.Success(id, _engineStrategy!.Get()),
                IpcMethods.EngineStrategySet => SetEngineStrategy(request),
                _ => throw new InvalidOperationException("unreachable — IsKnown already filtered"),
            };
            if (IpcMethods.IsWrite(request.Method))
                _logger.LogInformation("Audit: write request {RequestId} {Method} -> {Outcome} in {ElapsedMs} ms",
                    id, request.Method, response.Ok ? "ok" : response.Error?.Code.ToString(), sw.Elapsed.TotalMilliseconds);
            else
                _logger.LogInformation(ServiceLogEvents.ReadRequestCompleted, "Request {RequestId} {Method} ok in {ElapsedMs} ms",
                    id, request.Method, sw.Elapsed.TotalMilliseconds);
            return response;
        }
        catch (ProxyControlException ex)
        {
            _logger.LogWarning("Audit: write request {RequestId} {Method} -> OperationFailed: {Reason}", id, request.Method, ex.Message);
            return IpcResponse.Failure(id, IpcErrorCode.OperationFailed, ex.Message);
        }
        catch (NicSelectionRejectedException ex)
        {
            // Well-formed request, but it named NICs that are not current candidates: a
            // parameter problem (the message lists only NIC names — no secrets), nothing changed.
            _logger.LogWarning("Audit: write request {RequestId} {Method} -> InvalidParams: {Reason}", id, request.Method, ex.Message);
            return IpcResponse.Failure(id, IpcErrorCode.InvalidParams, ex.Message);
        }
        catch (SettingsRejectedException ex)
        {
            _logger.LogWarning("Audit: write request {RequestId} {Method} -> {Code}: {Reason}", id, request.Method, ex.Code, ex.Message);
            return IpcResponse.Failure(id, ex.Code, ex.Message);
        }
        catch (Exception ex)
        {
            // Detail goes to the log only; the client gets a generic message (no internals leak).
            _logger.LogError(ex, "Request {RequestId} {Method} failed", id, request.Method);
            return IpcResponse.Failure(id, IpcErrorCode.InternalError, "Internal service error (see service log).");
        }
    }

    private async Task<IpcResponse> ProxyStartAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        IpcProxyStartParams parameters;
        try
        {
            parameters = request.Params is { ValueKind: JsonValueKind.Object } p
                ? p.Deserialize<IpcProxyStartParams>(IpcJson.Options) ?? new IpcProxyStartParams()
                : new IpcProxyStartParams();
        }
        catch (JsonException)
        {
            return IpcResponse.Failure(request.Id, IpcErrorCode.InvalidParams, "proxy.start parameters are malformed.");
        }

        if (!parameters.UserConsent)
        {
            _logger.LogWarning("Audit: write request {RequestId} proxy.start rejected: no user consent", request.Id);
            return IpcResponse.Failure(request.Id, IpcErrorCode.ConsentRequired,
                "Enabling the proxy requires explicit user confirmation (userConsent: true).");
        }

        int port = parameters.Port ?? LocalProxyOptions.DefaultPort;
        if (port is < MinProxyPort or > 65535)
            return IpcResponse.Failure(request.Id, IpcErrorCode.InvalidParams,
                $"Proxy port must be in {MinProxyPort}..65535 (got {port}).");

        _logger.LogInformation("Audit: proxy.start requested by request {RequestId} (loopback port {Port}, user consent given)",
            request.Id, port);
        return IpcResponse.Success(request.Id, await _proxy!.StartAsync(port, cancellationToken).ConfigureAwait(false));
    }

    private async Task<IpcResponse> NicSelectAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        IpcNicSelectParams parameters;
        try
        {
            parameters = request.Params is { ValueKind: JsonValueKind.Object } p
                ? p.Deserialize<IpcNicSelectParams>(IpcJson.Options) ?? new IpcNicSelectParams()
                : new IpcNicSelectParams();
        }
        catch (JsonException)
        {
            return IpcResponse.Failure(request.Id, IpcErrorCode.InvalidParams, "nics.select parameters are malformed.");
        }

        if (!parameters.UserConsent)
        {
            _logger.LogWarning("Audit: write request {RequestId} nics.select rejected: no user consent", request.Id);
            return IpcResponse.Failure(request.Id, IpcErrorCode.ConsentRequired,
                "Changing the NIC selection requires explicit user confirmation (userConsent: true).");
        }

        if (parameters.NicNames is { Count: > MaxSelectedNics })
        {
            return IpcResponse.Failure(request.Id, IpcErrorCode.InvalidParams,
                $"nics.select accepts at most {MaxSelectedNics} NIC names.");
        }

        int requested = parameters.NicNames?.Count ?? 0;
        _logger.LogInformation("Audit: nics.select requested by request {RequestId} ({Description}, user consent given)",
            request.Id, requested == 0 ? "automatic mode" : $"{requested} NIC name(s)");
        return IpcResponse.Success(request.Id, await _nicSelection!.SelectAsync(parameters, cancellationToken).ConfigureAwait(false));
    }

    private IpcResponse SetAppRules(IpcRequest request)
    {
        IpcAppRulesSetParams parameters;
        try
        {
            parameters = request.Params is { ValueKind: JsonValueKind.Object } p
                ? p.Deserialize<IpcAppRulesSetParams>(IpcJson.Options) ?? new IpcAppRulesSetParams()
                : new IpcAppRulesSetParams();
        }
        catch (JsonException)
        {
            return IpcResponse.Failure(request.Id, IpcErrorCode.InvalidParams, "apps.rules.set parameters are malformed.");
        }

        if (!parameters.UserConsent)
        {
            _logger.LogWarning("Audit: write request {RequestId} apps.rules.set rejected: no user consent", request.Id);
            return IpcResponse.Failure(request.Id, IpcErrorCode.ConsentRequired,
                "Changing the per-application rules requires explicit user confirmation (userConsent: true).");
        }

        // Paths can contain user names, so only the count is logged.
        _logger.LogInformation("Audit: apps.rules.set requested by request {RequestId} ({Count} rule(s), user consent given)",
            request.Id, parameters.Rules?.Count ?? 0);
        return IpcResponse.Success(request.Id, _appRules!.Set(parameters));
    }

    private IpcResponse SetEngineStrategy(IpcRequest request)
    {
        IpcEngineStrategySetParams parameters;
        try
        {
            parameters = request.Params is { ValueKind: JsonValueKind.Object } p
                ? p.Deserialize<IpcEngineStrategySetParams>(IpcJson.Options) ?? new IpcEngineStrategySetParams()
                : new IpcEngineStrategySetParams();
        }
        catch (JsonException)
        {
            return IpcResponse.Failure(request.Id, IpcErrorCode.InvalidParams, "engine.strategy.set parameters are malformed.");
        }

        if (!parameters.UserConsent)
        {
            _logger.LogWarning("Audit: write request {RequestId} engine.strategy.set rejected: no user consent", request.Id);
            return IpcResponse.Failure(request.Id, IpcErrorCode.ConsentRequired,
                "Changing the balancing strategy requires explicit user confirmation (userConsent: true).");
        }

        IpcEngineStrategyResult result = _engineStrategy!.Set(parameters);
        // Logged after validation, so this is always one of the supported names.
        _logger.LogInformation("Audit: engine.strategy.set by request {RequestId} saved {Strategy} (restart required: {RestartRequired}, user consent given)",
            request.Id, result.Saved, result.RestartRequired);
        return IpcResponse.Success(request.Id, result);
    }
}
