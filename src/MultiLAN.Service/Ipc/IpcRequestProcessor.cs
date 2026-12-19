using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Service.Proxy;

namespace MultiLAN.Service.Ipc;

/// <summary>
/// Validates and dispatches one parsed <see cref="IpcRequest"/>: the Phase 4 read-only
/// methods (status / nics / statistics) and the VELO-31 proxy-control methods
/// (proxy.status / proxy.start / proxy.stop, docs/adr/0011). Pure logic — no transport — so
/// validation and error mapping are unit-testable without pipes.
///
/// Security posture: only known methods exist, the protocol version is gated strictly,
/// provider exceptions are logged with detail but reported to the client as a generic
/// <see cref="IpcErrorCode.InternalError"/>, and request payloads are never logged (the
/// protocol carries no credentials). Write methods are audit-logged (method, outcome and the
/// validated port only) and <c>proxy.start</c> requires the explicit
/// <see cref="IpcProxyStartParams.UserConsent"/> flag; the only state they can change is
/// whether the loopback-only proxy listens — never a Windows setting.
/// </summary>
public sealed class IpcRequestProcessor
{
    private readonly Func<IpcStatusResult> _status;
    private readonly Func<IpcNicListResult> _nics;
    private readonly Func<EngineStatistics> _statistics;
    private readonly IProxyControl? _proxy;
    private readonly ILogger _logger;

    /// <summary>Lowest proxy port accepted over IPC (privileged ports are refused).</summary>
    public const int MinProxyPort = 1024;

    /// <param name="proxy">Proxy control (VELO-31); null = the proxy methods answer <see cref="IpcErrorCode.UnknownMethod"/>.</param>
    public IpcRequestProcessor(
        Func<IpcStatusResult> status,
        Func<IpcNicListResult> nics,
        Func<EngineStatistics> statistics,
        ILogger logger,
        IProxyControl? proxy = null)
    {
        _proxy = proxy;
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
        if (!IpcMethods.IsKnown(request.Method) || (isProxyMethod && _proxy is null))
        {
            _logger.LogWarning("Rejected request {RequestId}: unknown method '{Method}'", id, request.Method);
            return IpcResponse.Failure(id, IpcErrorCode.UnknownMethod,
                $"Unknown method '{request.Method}'. Supported: status, nics, statistics" +
                (_proxy is null ? "." : ", proxy.status, proxy.start, proxy.stop."));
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
                _ => throw new InvalidOperationException("unreachable — IsKnown already filtered"),
            };
            if (IpcMethods.IsWrite(request.Method))
                _logger.LogInformation("Audit: write request {RequestId} {Method} -> {Outcome} in {ElapsedMs} ms",
                    id, request.Method, response.Ok ? "ok" : response.Error?.Code.ToString(), sw.Elapsed.TotalMilliseconds);
            else
                _logger.LogInformation("Request {RequestId} {Method} ok in {ElapsedMs} ms",
                    id, request.Method, sw.Elapsed.TotalMilliseconds);
            return response;
        }
        catch (ProxyControlException ex)
        {
            _logger.LogWarning("Audit: write request {RequestId} {Method} -> OperationFailed: {Reason}", id, request.Method, ex.Message);
            return IpcResponse.Failure(id, IpcErrorCode.OperationFailed, ex.Message);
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
}
