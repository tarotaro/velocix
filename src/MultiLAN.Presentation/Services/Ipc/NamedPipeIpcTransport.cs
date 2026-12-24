using System.IO.Pipes;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Presentation.Services.Ipc;

/// <summary>
/// Default <see cref="IIpcTransport"/>: one short-lived named-pipe connection per request.
/// On Windows this is the real ACL-restricted pipe the service creates; on Unix the .NET
/// runtime implements the same API over Unix domain sockets, so development hosts and
/// loopback tests exercise the identical code path (docs/adr/0004-service-host-and-ipc.md).
///
/// Per-request connections keep the client stateless: a service restart or pipe break is
/// simply observed by the next request, which <see cref="IpcServiceConnection"/> maps onto
/// its explicit availability states.
/// </summary>
public sealed class NamedPipeIpcTransport : IIpcTransport
{
    private readonly IpcServiceConnectionOptions _options;

    public NamedPipeIpcTransport(IpcServiceConnectionOptions? options = null)
        => _options = options ?? new IpcServiceConnectionOptions();

    public async Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Asynchronous: on Windows a synchronous pipe would block a thread-pool thread while
        // waiting for the response (VELO-105).
        await using NamedPipeClientStream pipe = new(
            ".", _options.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        await ConnectWithTimeoutAsync(pipe, cancellationToken);

        using var exchange = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        exchange.CancelAfter(_options.RequestTimeout);
        try
        {
            await IpcFraming.WriteJsonFrameAsync(pipe, request, exchange.Token);
            IpcResponse? response = await IpcFraming.ReadJsonFrameAsync<IpcResponse>(
                pipe, _options.MaxResponseBytes, exchange.Token);
            if (response is null)
                throw new IOException("The service closed the connection without responding.");
            return response;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {_options.RequestTimeout} talking to service pipe '{_options.PipeName}'.");
        }
    }

    private async Task ConnectWithTimeoutAsync(NamedPipeClientStream pipe, CancellationToken cancellationToken)
    {
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connect.CancelAfter(_options.ConnectTimeout);
        try
        {
            await pipe.ConnectAsync(connect.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Timed out after {_options.ConnectTimeout} connecting to service pipe '{_options.PipeName}' (is the service running?).");
        }
    }
}
