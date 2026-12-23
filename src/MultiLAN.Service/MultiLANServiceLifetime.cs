using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace MultiLAN.Service;

/// <summary>
/// Bridges the generic-host lifetime (Ctrl+C in console mode, SCM start/stop/shutdown in
/// service mode) onto <see cref="MultiLANServiceHost"/>. This is the ONLY difference the
/// execution mode makes: the host logic itself is shared and identical.
///
/// Stop is cancellation-aware with a grace period: the shutdown token cancels an in-flight
/// start; stopping gives the host a bounded window to drain IPC connections and dispose
/// the engine before the process exits.
///
/// Fatal failures (VELO-87) — the host cannot start, or its IPC server gave up after the
/// retry limit — terminate the process with exit code 1 instead of stopping the generic
/// host. A generic-host stop makes WindowsServiceLifetime report SERVICE_STOPPED with
/// code 0 (it ignores <see cref="Environment.ExitCode"/>), which the SCM treats as a normal
/// stop, so the installed recovery action (restart) would never run.
/// </summary>
internal sealed class MultiLANServiceLifetime : BackgroundService
{
    private const int FatalExitCode = 1;
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(15);

    private readonly MultiLANServiceHost _host;
    private readonly ILogger<MultiLANServiceLifetime> _logger;
    private readonly Action<int> _exitProcess;

    /// <param name="exitProcess">Terminates the process at once with the given exit code, after flushing the logs.</param>
    public MultiLANServiceLifetime(
        MultiLANServiceHost host,
        ILogger<MultiLANServiceLifetime> logger,
        Action<int> exitProcess)
    {
        _host = host;
        _logger = logger;
        _exitProcess = exitProcess;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _host.StartAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return; // shutdown raced the start; the host cleaned up after itself
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Service host failed to start; exiting non-zero");
            ExitAbnormally(stoppingToken); // the host already cleaned up after itself
            return;
        }

        await Task.WhenAny(_host.IpcFailed, Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken));
        if (stoppingToken.IsCancellationRequested)
        {
            await StopHostAsync();
            return;
        }

        _logger.LogCritical(
            "IPC server gave up after the retry limit; stopping the service host and exiting with code {ExitCode}",
            FatalExitCode);
        // Release the proxy port and the engine first, but never let a stuck cleanup keep the
        // process alive: that would be the unreachable-but-Running service all over again.
        await Task.WhenAny(Task.Run(StopHostAsync, CancellationToken.None), Task.Delay(ShutdownGrace, CancellationToken.None));
        ExitAbnormally(stoppingToken);
    }

    /// <summary>
    /// Exits with <see cref="FatalExitCode"/>, unless a stop was requested meanwhile: the
    /// operator's stop wins, otherwise the SCM would restart a service that was just stopped.
    /// </summary>
    private void ExitAbnormally(CancellationToken stoppingToken)
    {
        if (!stoppingToken.IsCancellationRequested)
            _exitProcess(FatalExitCode);
    }

    private async Task StopHostAsync()
    {
        using var grace = new CancellationTokenSource(ShutdownGrace);
        try
        {
            await _host.StopAsync(grace.Token);
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Service host did not stop within {Grace}; forcing exit", ShutdownGrace);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Service host stop failed");
        }
    }
}
