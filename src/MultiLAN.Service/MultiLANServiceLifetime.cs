using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MultiLAN.Core.Ipc;

namespace MultiLAN.Service;

/// <summary>
/// Bridges the generic-host lifetime (Ctrl+C in console mode, SCM start/stop/shutdown in
/// service mode) onto <see cref="MultiLANServiceHost"/>. This is the ONLY difference the
/// execution mode makes: the host logic itself is shared and identical.
///
/// Stop is cancellation-aware with a grace period: the shutdown token cancels an in-flight
/// start; stopping gives the host a bounded window to drain IPC connections and dispose
/// the engine before the process exits.
/// </summary>
internal sealed class MultiLANServiceLifetime : BackgroundService
{
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(15);

    private readonly MultiLANServiceHost _host;
    private readonly ILogger<MultiLANServiceLifetime> _logger;
    private readonly IHostApplicationLifetime _appLifetime;

    public MultiLANServiceLifetime(
        MultiLANServiceHost host,
        ILogger<MultiLANServiceLifetime> logger,
        IHostApplicationLifetime appLifetime)
    {
        _host = host;
        _logger = logger;
        _appLifetime = appLifetime;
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
            Environment.ExitCode = 1; // SCM recovery actions key off abnormal termination
            _appLifetime.StopApplication();
            return;
        }

        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Expected: host shutdown requested.
        }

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

        if (_host.State == IpcServiceState.Error)
            _logger.LogError("Exiting with the host in Error state (see earlier critical log entries)");
    }
}
