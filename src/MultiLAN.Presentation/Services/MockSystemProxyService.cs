using MultiLAN.SystemProxy;

namespace MultiLAN.Presentation.Services;

/// <summary>
/// In-memory <see cref="ISystemProxyService"/> for the WPF designer and unit tests
/// (VELO-54). Backed by <see cref="InMemoryWinINETProxyStore"/> + a temp directory, so it
/// never touches a real registry and behaves like the production manager (same safety
/// rules). Clearly synthetic in the designer — never presented as a real setting.
/// </summary>
public sealed class MockSystemProxyService : ISystemProxyService, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "velocix-mock-sysproxy-" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryWinINETProxyStore _store;
    private readonly SystemProxyManager _manager;

    public MockSystemProxyService()
    {
        Directory.CreateDirectory(_dir);
        _store = new InMemoryWinINETProxyStore();
        _manager = new SystemProxyManager(_store, new SystemProxyPaths(_dir));
    }

    /// <summary>The backing in-memory store (tests seed/assert registry-like state directly).</summary>
    public InMemoryWinINETProxyStore Store => _store;

    /// <summary>Seeds the mock's baseline values (only the ones provided become present).</summary>
    public MockSystemProxyService WithValues(int? proxyEnable = null, string? proxyServer = null, string? proxyOverride = null)
    {
        _store.WithValues(proxyEnable, proxyServer, null, proxyOverride);
        return this;
    }

    public SystemProxyStatus GetStatus() => _manager.GetStatus();

    public SystemProxyApplyResult Apply(int port) => _manager.Apply(port);

    public SystemProxyRestoreResult Restore() => _manager.Restore();

    public string BackupFilePath => _manager.Paths.BackupFile;

    public string LogFilePath => _manager.Paths.LogFile;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }
}
