namespace MultiLAN.Core.Net.Proxy.SystemProxy;

/// <summary>
/// An in-memory <see cref="ISystemProxyStore"/> + <see cref="ISystemProxyBackupStore"/> for
/// tests and non-Windows design-time use: it models the live WinINET configuration and the
/// durable backup as plain fields, so the security-critical <see cref="SystemProxyManager"/>
/// (backup / apply / restore / conflict) can be exercised in full on any OS.
///
/// It also offers knobs to simulate the Windows failure modes the manager must survive:
/// unavailability, organization policy, a write that fails, a read that fails (so restore's verifying read is exercised), and a "sticky" write that silently
/// refuses to change a field (so restore verification catches it).
/// </summary>
public sealed class InMemorySystemProxyStore : ISystemProxyStore, ISystemProxyBackupStore
{
    private WinInetProxySettings _current;
    private SystemProxyBackup? _backup;

    public InMemorySystemProxyStore(WinInetProxySettings? initial = null)
    {
        _current = initial ?? WinInetProxySettings.Direct;
    }

    // ---- test knobs --------------------------------------------------------------------------

    /// <summary>When false, the manager must refuse to apply/restore and report unavailability.</summary>
    public bool IsAvailable { get; set; } = true;

    /// <summary>When true, the manager must treat the proxy as owned by organization policy.</summary>
    public bool IsManagedByPolicy { get; set; }

    /// <summary>When true, <see cref="Write"/> throws <see cref="SystemProxyStoreException"/>.</summary>
    public bool FailWrites { get; set; }

    /// <summary>
    /// When true, <see cref="Read"/> throws <see cref="SystemProxyStoreException"/> — simulating
    /// a Win32 query failure the manager must survive (VELO-291 review P2-1: Restore's verifying
    /// read must not escape its "never throws" contract).
    /// </summary>
    public bool FailReads { get; set; }

    /// <summary>
    /// When set, <see cref="Write"/> ignores the incoming value and leaves <see cref="Current"/>
    /// at this value instead — simulating a write the OS silently rejects, which the restore
    /// verification must detect.
    /// </summary>
    public WinInetProxySettings? StickyValue { get; set; }

    /// <summary>Number of times <see cref="Write"/> was called (to assert "nothing changed" paths).</summary>
    public int WriteCount { get; private set; }

    /// <summary>The live configuration, for test assertions.</summary>
    public WinInetProxySettings Current => _current;

    // ---- ISystemProxyStore -------------------------------------------------------------------

    public WinInetProxySettings Read()
    {
        if (FailReads) throw new SystemProxyStoreException("simulated read failure");
        return _current;
    }

    public void Write(WinInetProxySettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        WriteCount++;
        if (FailWrites) throw new SystemProxyStoreException("simulated write failure");
        _current = StickyValue ?? settings;
    }

    // ---- ISystemProxyBackupStore -------------------------------------------------------------

    public SystemProxyBackup? Load() => _backup;

    public void Save(SystemProxyBackup backup) => _backup = backup ?? throw new ArgumentNullException(nameof(backup));

    public void Clear() => _backup = null;
}
