using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// Write side of the service connection (VELO-31, docs/adr/0011): enable / disable the
/// service-hosted loopback proxy. Implementations never throw for service-side problems
/// (only caller cancellation propagates); failures come back as
/// <see cref="ProxyCommandResult.Success"/> = false with a reason.
///
/// Callers must obtain explicit user confirmation before <see cref="StartProxyAsync"/>: the
/// request carries the consent flag and the service rejects requests without it.
/// </summary>
public interface IProxyControlConnection
{
    Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default);

    Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a proxy control command.</summary>
/// <param name="Success">True when the service applied the command.</param>
/// <param name="Status">Proxy state after the command (null when the service could not be reached).</param>
/// <param name="ErrorCode">The service's error code, when it answered with an error.</param>
/// <param name="Error">Human-readable failure reason; null on success.</param>
public sealed record ProxyCommandResult(bool Success, IpcProxyStatusResult? Status, IpcErrorCode? ErrorCode, string? Error)
{
    public static ProxyCommandResult Ok(IpcProxyStatusResult status) => new(true, status, null, null);

    public static ProxyCommandResult Fail(string error, IpcErrorCode? code = null) => new(false, null, code, error);
}
