using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Service.Ipc;

/// <summary>
/// Serves the Phase 4 IPC contract over a named pipe (Windows) / Unix domain socket
/// (.NET's implementation of <see cref="NamedPipeServerStream"/> on Unix — the same code
/// path is used for cross-process development and loopback tests on macOS/Linux).
///
/// Lifecycle and robustness:
/// <list type="bullet">
/// <item>Start creates the first pipe instance eagerly (misconfiguration fails fast) and
/// runs a supervised accept loop; transient faults (pipe creation/wait) are retried with a
/// delay and, after <see cref="MultiLANServiceOptions.MaxAcceptLoopRetries"/> consecutive
/// faults, the server reports <see cref="FatalError"/> instead of spinning forever.</item>
/// <item>Concurrency is bounded by a semaphore (backpressure: the accept loop stops taking
/// new connections while full); each connection is handled on its own task, supports
/// request/response reuse, enforces the request size limit <em>before</em> buffering the
/// body, and is closed after <see cref="MultiLANServiceOptions.ConnectionIdleTimeout"/>
/// of idleness.</item>
/// <item>Stop cancels the loop and every handler, disposes the pending pipe to unblock
/// waits, and waits for both with a grace timeout. Stopping never touches Windows
/// network configuration — the server only ever opened a local pipe.</item>
/// </list>
///
/// Access control: on Windows the pipe is created with an explicit ACL (SYSTEM and
/// Administrators full control; interactive users read/write for GUI clients; the service's
/// own account read/write plus creating further instances; everyone
/// else denied). On Unix there is no pipe ACL API; the runtime's Unix domain socket file
/// permissions apply, which is acceptable for the development/test use Unix mode serves —
/// the production target is Windows (docs/adr/0004-service-host-and-ipc.md).
/// </summary>
public sealed class IpcServer : IAsyncDisposable
{
    /// <summary>Grace period StopAsync gives the accept loop and handlers to exit.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    private readonly MultiLANServiceOptions _options;
    private readonly IpcRequestProcessor _processor;
    private readonly ILogger<IpcServer> _logger;
    private readonly Func<NamedPipeServerStream> _pipeFactory;
    private readonly Func<TimeSpan> _retryDelay;
    private readonly SemaphoreSlim _slots;
    private readonly object _handlerLock = new();
    private readonly List<Task> _handlerTasks = new();

    // Recreated on every StartAsync: the server is restartable (the host's state machine
    // allows start-from-Stopped, and embedders may reuse the instance), so a lifetime
    // token cancelled by a previous StopAsync must never poison a later start.
    private CancellationTokenSource? _lifetime;
    private Task? _acceptLoop;
    private NamedPipeServerStream? _currentPipe;

    /// <summary>
    /// Raised when the accept loop gave up after too many consecutive faults. The host maps
    /// this to <see cref="MultiLAN.Core.Ipc.IpcServiceState.Error"/>.
    /// </summary>
    public event Action? FatalError;

    public IpcServer(
        MultiLANServiceOptions options,
        IpcRequestProcessor processor,
        ILogger<IpcServer> logger,
        Func<NamedPipeServerStream>? pipeFactory = null,
        Func<TimeSpan>? retryDelay = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(processor);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _processor = processor;
        _logger = logger;
        _pipeFactory = pipeFactory ?? (() => CreateDefaultPipe(options.PipeName, options.MaxConcurrentConnections));
        _retryDelay = retryDelay ?? (() => options.AcceptLoopRetryDelay);
        _slots = new SemaphoreSlim(options.MaxConcurrentConnections, options.MaxConcurrentConnections);
    }

    /// <summary>True while the accept loop is running.</summary>
    public bool IsListening { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_acceptLoop is not null)
            throw new InvalidOperationException("IPC server is already started.");

        // Fail fast on a persistently broken configuration (bad pipe name, ACL errors);
        // transient faults after this point are handled by the supervised loop.
        NamedPipeServerStream first = _pipeFactory();
        Interlocked.Exchange(ref _currentPipe, first);

        CancellationTokenSource lifetime = new();
        _lifetime = lifetime;
        CancellationToken lifetimeToken = lifetime.Token;

        IsListening = true;
        _acceptLoop = Task.Run(async () =>
        {
            try
            {
                await AcceptLoopAsync(first, lifetimeToken);
            }
            catch (OperationCanceledException)
            {
                // Expected on StopAsync.
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "IPC accept loop crashed unexpectedly");
                FatalError?.Invoke();
            }
            finally
            {
                IsListening = false;
            }
        });

        _logger.LogInformation("IPC server listening on pipe '{PipeName}' (max {MaxConnections} concurrent connections)",
            _options.PipeName, _options.MaxConcurrentConnections);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Task? loop = _acceptLoop;
        if (loop is null)
        {
            IsListening = false;
            return;
        }

        CancellationTokenSource? lifetime = _lifetime;
        _lifetime = null;
        if (lifetime is not null)
            await lifetime.CancelAsync();
        Interlocked.Exchange(ref _currentPipe, null)?.Dispose(); // unblock WaitForConnectionAsync

        await WithGraceAsync(loop, "accept loop", cancellationToken);

        Task[] handlers;
        lock (_handlerLock)
        {
            _handlerTasks.RemoveAll(t => t.IsCompleted);
            handlers = _handlerTasks.ToArray();
        }
        if (handlers.Length > 0)
            await WithGraceAsync(Task.WhenAll(handlers), "connection handlers", cancellationToken);

        IsListening = false;
        _acceptLoop = null; // allows a later StartAsync (restartable server)
        _logger.LogInformation("IPC server stopped");
    }

    public ValueTask DisposeAsync()
    {
        // StopAsync cancels the loop and handlers; the CTS/semaphore hold no unmanaged
        // resources that require deterministic disposal, and disposing them here could
        // race stragglers after a grace-timeout exit, so they are left to GC.
        return new ValueTask(StopAsync().ContinueWith(
            _ => GC.SuppressFinalize(this),
            TaskScheduler.Default));
    }

    // ---- accept loop -------------------------------------------------------------------

    private async Task AcceptLoopAsync(NamedPipeServerStream initialPipe, CancellationToken ct)
    {
        NamedPipeServerStream? pending = initialPipe;
        try
        {
            int consecutiveFaults = 0;

            while (!ct.IsCancellationRequested)
            {
                await _slots.WaitAsync(ct); // backpressure: full ⇒ stop accepting (OCE on cancel)

                NamedPipeServerStream pipe;
                try
                {
                    pipe = pending ?? _pipeFactory();
                    pending = null;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _slots.Release();
                    if (!RegisterFault(ref consecutiveFaults, ex)) return;
                    if (!await DelayFaultRetryAsync(ct)) return;
                    pending = TryCreateReplacementPipe();
                    continue;
                }

                Interlocked.Exchange(ref _currentPipe, pipe);
                if (await TryWaitForConnectionAsync(pipe, ct))
                {
                    consecutiveFaults = 0;
                    Interlocked.Exchange(ref _currentPipe, null);
                    // Create the next instance before this connection can end. Otherwise a fast handler
                    // disposes the only instance, and on Unix that drops clients already queued on the
                    // socket (VELO-105). Only this loop takes slots, so a free one stays free. A failure
                    // is retried, and counted as a fault, by the next iteration.
                    if (_slots.CurrentCount > 0) pending = TryCreateReplacementPipe();
                    TrackHandler(Task.Run(() => HandleConnectionAsync(pipe, ct)));
                    continue;
                }

                _slots.Release();
                if (ct.IsCancellationRequested) return;

                if (!RegisterFault(ref consecutiveFaults, null)) return;
                if (!await DelayFaultRetryAsync(ct)) return;
                pending = TryCreateReplacementPipe();
            }
        }
        finally
        {
            // Shutdown can arrive while a re-created replacement pipe is still pending
            // (e.g. OCE from the semaphore wait); dispose it so the handle never waits
            // on the finalizer. Once a pipe is handed to a connection, the handler owns
            // it (pending is null by then).
            pending?.Dispose();
        }
    }

    private NamedPipeServerStream? TryCreateReplacementPipe()
    {
        try
        {
            return _pipeFactory();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "IPC pipe re-creation failed; will retry on the next loop iteration");
            return null;
        }
    }

    /// <summary>Counts one fault and reports <see cref="FatalError"/> when the retry budget
    /// is exhausted. Returns false when the loop must exit (budget spent).</summary>
    private bool RegisterFault(ref int consecutiveFaults, Exception? cause)
    {
        consecutiveFaults++;
        _logger.LogError(cause, "IPC accept loop fault {Count}/{Max}",
            consecutiveFaults, _options.MaxAcceptLoopRetries);

        if (consecutiveFaults > _options.MaxAcceptLoopRetries)
        {
            _logger.LogCritical("IPC accept loop gave up after {Count} consecutive faults", consecutiveFaults);
            FatalError?.Invoke();
            return false;
        }
        return true;
    }

    /// <summary>Waits out the retry delay. Returns false when shutdown cancelled the wait.</summary>
    private async Task<bool> DelayFaultRetryAsync(CancellationToken ct)
    {
        TimeSpan delay = _retryDelay();
        if (delay <= TimeSpan.Zero) return !ct.IsCancellationRequested;
        try
        {
            await Task.Delay(delay, ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<bool> TryWaitForConnectionAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await pipe.WaitForConnectionAsync(ct);
            return true;
        }
        catch (OperationCanceledException)
        {
            pipe.Dispose();
            return false;
        }
        catch (ObjectDisposedException)
        {
            // StopAsync disposed the pending pipe to unblock the wait.
            pipe.Dispose();
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "IPC pipe connection wait failed");
            pipe.Dispose();
            return false;
        }
    }

    // ---- connection handling -----------------------------------------------------------

    private void TrackHandler(Task handler)
    {
        lock (_handlerLock)
        {
            _handlerTasks.RemoveAll(t => t.IsCompleted);
            _handlerTasks.Add(handler);
        }
    }

    private async Task HandleConnectionAsync(NamedPipeServerStream pipe, CancellationToken shutdown)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        try
        {
            _logger.LogDebug("IPC connection opened");
            while (!shutdown.IsCancellationRequested)
            {
                IpcRequest? request;
                try
                {
                    using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    readTimeout.CancelAfter(_options.ConnectionIdleTimeout);
                    request = await IpcFraming.ReadJsonFrameAsync<IpcRequest>(
                        pipe, _options.MaxRequestBytes, readTimeout.Token);
                }
                catch (IpcProtocolException ex)
                {
                    // Best-effort error reply (the peer may still be readable), then close.
                    await TryWriteResponseAsync(pipe, IpcResponse.Failure(0, ex.Code, ex.Message));
                    _logger.LogWarning("IPC connection closed by peer protocol violation: {Reason}", ex.Message);
                    return;
                }
                catch (OperationCanceledException) when (!shutdown.IsCancellationRequested)
                {
                    _logger.LogDebug("IPC idle connection closed after {Timeout}", _options.ConnectionIdleTimeout);
                    return;
                }

                if (request is null) return; // clean EOF: the client closed after its last request

                IpcResponse response = await _processor.ProcessAsync(request, linked.Token);
                byte[] body = JsonSerializer.SerializeToUtf8Bytes(response, IpcJson.Options);
                if (body.Length > _options.MaxResponseBytes)
                {
                    _logger.LogError(
                        "Response to request {RequestId} is {Bytes} bytes, exceeding the {Max}-byte limit; replying with a generic error",
                        request.Id, body.Length, _options.MaxResponseBytes);
                    response = IpcResponse.Failure(request.Id, IpcErrorCode.InternalError,
                        "Response exceeded the maximum size.");
                    body = JsonSerializer.SerializeToUtf8Bytes(response, IpcJson.Options);
                }

                await IpcFraming.WriteFrameAsync(pipe, body, linked.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown cancelled the in-flight read/write.
        }
        catch (IOException ex)
        {
            // Client vanished mid-write — normal for one-request-per-connection clients.
            _logger.LogDebug(ex, "IPC connection ended unexpectedly");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "IPC connection handler failed");
        }
        finally
        {
            pipe.Dispose();
            _slots.Release();
            _logger.LogDebug("IPC connection closed");
        }
    }

    private async Task TryWriteResponseAsync(NamedPipeServerStream pipe, IpcResponse response)
    {
        try
        {
            await IpcFraming.WriteJsonFrameAsync(pipe, response);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not deliver IPC error response");
        }
    }

    private async Task WithGraceAsync(Task task, string what, CancellationToken cancellationToken)
    {
        using var grace = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task completed = await Task.WhenAny(task, Task.Delay(ShutdownGrace, grace.Token)).ConfigureAwait(false);
        if (completed != task)
            _logger.LogWarning("IPC {What} did not exit within {Grace}", what, ShutdownGrace);
    }

    // ---- pipe creation -----------------------------------------------------------------

    // Asynchronous is required, not a tuning choice: on Windows the async methods of a synchronous
    // pipe block one thread-pool thread for each pending accept and read (VELO-105).
    private static NamedPipeServerStream CreateDefaultPipe(string pipeName, int maxInstances)
    {
        if (!OperatingSystem.IsWindows())
            return new NamedPipeServerStream(
                pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

        using WindowsIdentity self = WindowsIdentity.GetCurrent();
        return NamedPipeServerStreamAcl.Create(
            pipeName, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, CreatePipeSecurity(self.User!));
    }

    /// <summary>The production pipe ACL for a service running as <paramref name="serviceAccount"/>.</summary>
    [SupportedOSPlatform("windows")]
    public static PipeSecurity CreatePipeSecurity(SecurityIdentifier serviceAccount)
    {
        // Windows ACL: SYSTEM + Administrators (full control) and interactive users
        // (read/write — GUI clients run in an interactive session). No Everyone rule ⇒
        // every other principal is denied. Hardening follow-up (per-user SID scoping,
        // configurable ACL) is tracked in ADR 0004.
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        // INTERACTIVE needs ReadWrite | Synchronize, not just ReadData | WriteData:
        // NamedPipeClientStream(InOut) opens with GENERIC_READ | GENERIC_WRITE, which maps to
        // FILE_GENERIC_READ/WRITE (attributes, READ_CONTROL and SYNCHRONIZE included). With only
        // the data bits every non-elevated GUI user was denied (found on a real Windows 11
        // machine in VELO-31). CreateNewInstance is deliberately NOT granted, so interactive
        // users still cannot create (squat) server instances of this pipe.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier("S-1-5-4"), // NT AUTHORITY\INTERACTIVE (the GUI user)
            PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
        // The service's own account (LocalService when installed) must be able to create the next
        // instance while a client is connected. Without this rule every connected client was an
        // accept-loop fault, and one that stayed for a few seconds used up the retry budget —
        // which ends the process (VELO-87; the fault was observed on a real machine, runbook D.6).
        security.AddAccessRule(new PipeAccessRule(
            serviceAccount,
            PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance | PipeAccessRights.Synchronize,
            AccessControlType.Allow));
        return security;
    }
}
