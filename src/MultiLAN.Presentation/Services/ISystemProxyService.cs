using MultiLAN.SystemProxy;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// The dashboard's seam to the per-user Windows (WinINET) system proxy (VELO-54,
/// docs/adr/0014). Production is <see cref="SystemProxyServiceAdapter"/> over
/// <see cref="SystemProxyManager"/>; tests and the WPF designer use
/// <see cref="MockSystemProxyService"/> so no view-model logic ever needs a real registry.
///
/// All methods are synchronous (a few registry writes plus a wininet broadcast) and never
/// throw for expected failures — results carry the outcome and a credential-masked message.
/// </summary>
public interface ISystemProxyService
{
    /// <summary>Reads the full current state (values, policy, conflict, backup). Never throws.</summary>
    SystemProxyStatus GetStatus();

    /// <summary>Applies the VELOCIX loopback proxy on <paramref name="port"/> (consent is the caller's job).</summary>
    SystemProxyApplyResult Apply(int port);

    /// <summary>Restores the backed-up original settings and deletes the backup. Idempotent.</summary>
    SystemProxyRestoreResult Restore();

    /// <summary>Path of the backup record (diagnostics display; never shown as a clickable link).</summary>
    string BackupFilePath { get; }

    /// <summary>Path of the state-transition log (diagnostics display).</summary>
    string LogFilePath { get; }
}

/// <summary>
/// Production <see cref="ISystemProxyService"/>: a thin adapter over
/// <see cref="SystemProxyManager"/> so the presentation layer depends on an interface
/// (mockable) while the manager keeps all the safety logic.
/// </summary>
public sealed class SystemProxyServiceAdapter : ISystemProxyService
{
    private readonly SystemProxyManager _manager;

    public SystemProxyServiceAdapter(SystemProxyManager manager)
        => _manager = manager ?? throw new ArgumentNullException(nameof(manager));

    public SystemProxyStatus GetStatus() => _manager.GetStatus();

    public SystemProxyApplyResult Apply(int port) => _manager.Apply(port);

    public SystemProxyRestoreResult Restore() => _manager.Restore();

    public string BackupFilePath => _manager.Paths.BackupFile;

    public string LogFilePath => _manager.Paths.LogFile;
}
