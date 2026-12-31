namespace MultiLAN.Presentation.Services;

/// <summary>
/// Serializes the GUI's proxy-control operations (VELO-291 review P2-2): the dashboard's
/// enable/disable toggle and the tray's stop-only coordinator share ONE gate, so a start and
/// a stop can never be in flight at the same time. A stop that arrives while a dashboard
/// start is running is applied right after that start finishes — never concurrently.
///
/// Deliberate choices:
/// - No <c>ConfigureAwait(false)</c> inside the gate: the wrapped action's continuation runs
///   on the context that completed the wait (the UI thread when the dashboard calls in from
///   the dispatcher; the thread pool otherwise), matching how each caller already invokes its
///   proxy commands. The gate itself never touches the UI, so this is safe for any caller.
/// - No cancellation on the wait: a queued stop must not be droppable while the queue drains —
///   the tray's emergency stop is exactly the request that must survive a busy dashboard.
/// - Released in <c>finally</c>: an action that throws cannot wedge the gate for later callers.
/// </summary>
public sealed class ProxyControlGate
{
    private readonly SemaphoreSlim _semaphore = new(1, 1);

    /// <summary>
    /// Runs <paramref name="action"/> while holding the gate; the next caller waits until the
    /// action completes. Exceptions from the action propagate to the caller and still release
    /// the gate.
    /// </summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _semaphore.WaitAsync();
        try
        {
            return await action();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    /// <summary>
    /// Result-less overload of <see cref="RunAsync{T}(Func{Task{T}})"/> for callers (such as
    /// the dashboard toggle) whose wrapped action only produces side effects.
    /// </summary>
    public async Task RunAsync(Func<Task> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        await _semaphore.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            _semaphore.Release();
        }
    }
}