using System.Diagnostics;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Service.Ipc;

/// <summary>
/// Validates and dispatches one parsed <see cref="IpcRequest"/> to the read-only Phase 4
/// methods (status / nics / statistics). Pure logic — no transport — so validation and
/// error mapping are unit-testable without pipes.
///
/// Security posture: only the three known methods exist (there are no write operations in
/// Phase 4), the protocol version is gated strictly, provider exceptions are logged with
/// detail but reported to the client as a generic <see cref="IpcErrorCode.InternalError"/>,
/// and request payloads are never logged (the protocol carries no credentials, and logging
/// payloads by default would undermine that invariant later).
/// </summary>
public sealed class IpcRequestProcessor
{
    private readonly Func<IpcStatusResult> _status;
    private readonly Func<IpcNicListResult> _nics;
    private readonly Func<EngineStatistics> _statistics;
    private readonly ILogger _logger;

    public IpcRequestProcessor(
        Func<IpcStatusResult> status,
        Func<IpcNicListResult> nics,
        Func<EngineStatistics> statistics,
        ILogger logger)
    {
        _status = status ?? throw new ArgumentNullException(nameof(status));
        _nics = nics ?? throw new ArgumentNullException(nameof(nics));
        _statistics = statistics ?? throw new ArgumentNullException(nameof(statistics));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Processes one request and always returns a response (never throws).</summary>
    public IpcResponse Process(IpcRequest? request)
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

        if (!IpcMethods.IsKnown(request.Method))
        {
            _logger.LogWarning("Rejected request {RequestId}: unknown method '{Method}'", id, request.Method);
            return IpcResponse.Failure(id, IpcErrorCode.UnknownMethod,
                $"Unknown method '{request.Method}'. Phase 4 supports: status, nics, statistics.");
        }

        Stopwatch sw = Stopwatch.StartNew();
        try
        {
            IpcResponse response = request.Method switch
            {
                IpcMethods.Status => IpcResponse.Success(id, _status()),
                IpcMethods.Nics => IpcResponse.Success(id, _nics()),
                IpcMethods.Statistics => IpcResponse.Success(id, _statistics()),
                _ => throw new InvalidOperationException("unreachable — IsKnown already filtered"),
            };
            _logger.LogInformation("Request {RequestId} {Method} ok in {ElapsedMs} ms",
                id, request.Method, sw.Elapsed.TotalMilliseconds);
            return response;
        }
        catch (Exception ex)
        {
            // Detail goes to the log only; the client gets a generic message (no internals leak).
            _logger.LogError(ex, "Request {RequestId} {Method} failed", id, request.Method);
            return IpcResponse.Failure(id, IpcErrorCode.InternalError, "Internal service error (see service log).");
        }
    }
}
