using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services.Ipc;

/// <summary>
/// One-request-per-call transport seam for <see cref="IpcServiceConnection"/>. The default
/// implementation (<see cref="NamedPipeIpcTransport"/>) opens the pipe, sends one request,
/// reads one response and closes; tests and embedders can inject scripted transports
/// (same pattern as Core's <c>INicBoundConnector</c> seam) to drive every state of the
/// GUI error contract without a real service.
///
/// Implementations throw on transport failure (connect refused/timeout, access denied,
/// broken pipe); protocol-level error responses are returned as <see cref="IpcResponse"/>
/// with <see cref="IpcResponse.Ok"/> = false.
/// </summary>
public interface IIpcTransport
{
    Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default);
}
