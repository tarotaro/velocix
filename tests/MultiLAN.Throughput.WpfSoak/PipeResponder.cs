using System.IO;
using System.IO.Pipes;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Services.Ipc;

namespace MultiLAN.Throughput.WpfSoak;

/// <summary>
/// Answers the product's named-pipe client on a pipe of its own, which only the current user can open. Only the first
/// engine.strategy answer can be late; every other request, later strategy requests included, is answered at once.
/// </summary>
internal sealed class PipeResponder : IAsyncDisposable
{
    public const string PipeNamePrefix = "VELOCIX.WpfSoak.";

    private readonly IIpcTransport _answers;
    private readonly TimeSpan _firstStrategyDelay;
    private readonly Observation _progress;
    private readonly Action<Exception> _reportError;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _accepting;
    private int _strategyRequests;

    public PipeResponder(IIpcTransport answers, TimeSpan firstStrategyDelay, Observation progress, Action<Exception> reportError)
    {
        _answers = answers;
        _firstStrategyDelay = firstStrategyDelay;
        _progress = progress;
        _reportError = reportError;
        NamedPipeServerStream first = Listen(); // so that the client finds the pipe
        _accepting = Task.Run(() => AcceptAsync(first));
    }

    public string PipeName { get; } = $"{PipeNamePrefix}{Guid.NewGuid():N}";

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await _accepting.ConfigureAwait(false);
        _stop.Dispose();
    }

    private NamedPipeServerStream Listen() => new(PipeName, PipeDirection.InOut,
        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task AcceptAsync(NamedPipeServerStream pipe)
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                await pipe.WaitForConnectionAsync(_stop.Token).ConfigureAwait(false);
                NamedPipeServerStream connected = pipe;
                pipe = Listen();
                connections.RemoveAll(connection => connection.IsCompleted);
                connections.Add(Task.Run(() => ServeAsync(connected)));
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            _reportError(error);
        }
        finally
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            await Task.WhenAll(connections).ConfigureAwait(false);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        try
        {
            await using (pipe.ConfigureAwait(false))
            {
                while (await IpcFraming.ReadJsonFrameAsync<IpcRequest>(
                    pipe, IpcProtocol.DefaultMaxRequestBytes, _stop.Token).ConfigureAwait(false) is { } request)
                {
                    _progress.PipeRequested(request.Method ?? "");
                    if (request.Method == IpcMethods.EngineStrategy)
                        await AnswerStrategyAsync(pipe, request).ConfigureAwait(false);
                    else
                        await AnswerAsync(pipe, request).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (IOException) when (_stop.IsCancellationRequested) { /* The client closed while the run was ending. */ }
        catch (Exception error)
        {
            _reportError(error);
        }
    }

    private async Task AnswerStrategyAsync(NamedPipeServerStream pipe, IpcRequest request)
    {
        int number = Interlocked.Increment(ref _strategyRequests);
        _progress.StrategyPipe(number, "requested");
        if (number > 1 || _firstStrategyDelay == TimeSpan.Zero)
        {
            await AnswerAsync(pipe, request).ConfigureAwait(false);
            _progress.StrategyPipe(number, "answered");
            return;
        }

        // The client sends one request per connection, so this read ends when the client closes it.
        Task closed = WatchCloseAsync(pipe, number);
        await Task.Delay(_firstStrategyDelay, _stop.Token).ConfigureAwait(false);
        try
        {
            await AnswerAsync(pipe, request).ConfigureAwait(false);
            _progress.StrategyPipe(number, "answered");
        }
        catch (IOException)
        {
            _progress.StrategyPipe(number, "lateAnswerUndeliverable");
        }
        await closed.ConfigureAwait(false);
    }

    private async Task WatchCloseAsync(NamedPipeServerStream pipe, int number)
    {
        try
        {
            if (await pipe.ReadAsync(new byte[1], _stop.Token).ConfigureAwait(false) != 0)
                throw new InvalidDataException("The client sent a second request on one connection.");
        }
        catch (IOException) { /* Closed as well. */ }
        _progress.StrategyPipe(number, "clientClosed");
    }

    private async Task AnswerAsync(NamedPipeServerStream pipe, IpcRequest request) => await IpcFraming.WriteJsonFrameAsync(
        pipe, await _answers.RequestAsync(request, _stop.Token).ConfigureAwait(false), _stop.Token).ConfigureAwait(false);
}
