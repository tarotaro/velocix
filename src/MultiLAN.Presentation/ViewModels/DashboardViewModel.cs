using System.Collections.ObjectModel;
using System.ComponentModel;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.Server;
using MultiLAN.Presentation.Formatting;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.SystemProxy;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>
/// Root view model for the Phase 3 dashboard. Composes the three sources the dashboard needs:
/// the local NIC inventory (reused from Core), the service connection (its availability and,
/// when connected, live <see cref="EngineStatistics"/>), and the localizer.
///
/// It owns no network logic of its own — NIC classification comes from Core and transfer
/// statistics come from the service snapshot. When the service is unavailable (the default
/// today) every live field reports an explicit unavailable state and no measured bandwidth is
/// claimed.
/// </summary>
public class DashboardViewModel : ObservableObject, IDisposable
{
    private readonly INicInventory _inventory;
    private readonly IServiceConnection _service;
    private readonly ILocalizer _loc;
    private readonly Action<Action> _dispatch;
    private readonly PropertyChangedEventHandler _locHandler;

    private readonly IProxyControlConnection? _proxyControl;
    private readonly ISystemProxyService? _systemProxy;
    private readonly Func<string, string, bool>? _confirm;
    private readonly int _serviceLostRestoreThreshold;

    private ServiceSnapshot _snapshot;
    private int _candidateNicCount;
    private bool _isProxyBusy;
    private string _proxyMessage = string.Empty;

    // VELO-54 system proxy (WinINET) state.
    private SystemProxyStatus? _systemProxyStatus;
    private bool _isSystemProxyBusy;
    private string _systemProxyMessage = string.Empty;
    private int _serviceLostSnapshots;
    private bool _autoRestoredOnServiceLoss;

    /// <param name="dispatch">
    /// Marshals snapshot-driven updates onto the UI thread. Defaults to running inline (the
    /// right behaviour for tests); the WPF shell passes <c>Dispatcher.Invoke</c>.
    /// </param>
    /// <param name="proxyControl">
    /// Proxy enable/disable channel (VELO-31); null = use <paramref name="service"/> when it
    /// implements <see cref="IProxyControlConnection"/>, otherwise the toggle stays disabled.
    /// </param>
    /// <param name="confirm">
    /// Asks the user to confirm enabling the proxy: (title, message) → true when the user
    /// agreed. Null = no way to ask, so enabling is refused (consent is never assumed).
    /// </param>
    /// <param name="systemProxy">
    /// VELO-54 one-click Windows system-proxy (WinINET) channel. Null = the feature is
    /// hidden (designer / service-less builds); no Windows setting is ever touched.
    /// </param>
    /// <param name="serviceLostRestoreThreshold">
    /// Consecutive non-connected snapshots after which an applied system proxy is
    /// auto-restored (service stopped / crashed). Defaults to 3 (≈15 s at the 5 s poll
    /// interval) so a transient service restart does not flap the user's settings.
    /// </param>
    public DashboardViewModel(
        INicInventory inventory,
        IServiceConnection service,
        ILocalizer localizer,
        Action<Action>? dispatch = null,
        IProxyControlConnection? proxyControl = null,
        Func<string, string, bool>? confirm = null,
        ISystemProxyService? systemProxy = null,
        int serviceLostRestoreThreshold = 3)
    {
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _dispatch = dispatch ?? (action => action());
        _serviceLostRestoreThreshold = Math.Max(1, serviceLostRestoreThreshold);

        Nics = new ObservableCollection<NicRowViewModel>();
        RefreshCommand = new RelayCommand(Refresh);
        _proxyControl = proxyControl ?? service as IProxyControlConnection;
        _confirm = confirm;
        _systemProxy = systemProxy;
        ToggleProxyCommand = new RelayCommand(() => _ = ToggleProxyAsync(), () => CanToggleProxy);
        ToggleSystemProxyCommand = new RelayCommand(() => _ = ToggleSystemProxyAsync(), () => CanToggleSystemProxy);
        RestoreSystemProxyCommand = new RelayCommand(() => _ = RestoreSystemProxyAsync(), () => CanRestoreSystemProxy);

        _snapshot = _service.Current;
        _service.SnapshotChanged += OnServiceSnapshotChanged;
        _locHandler = (_, _) => RaiseLocalizedTextChanged();
        _loc.PropertyChanged += _locHandler;

        Refresh();
    }

    public ILocalizer Localizer => _loc;

    public ObservableCollection<NicRowViewModel> Nics { get; }

    public RelayCommand RefreshCommand { get; }

    /// <summary>Enables (after confirmation) or disables the service-hosted local proxy.</summary>
    public RelayCommand ToggleProxyCommand { get; }

    /// <summary>
    /// VELO-54 one-click system proxy: enables the Windows user proxy (consent + conflict
    /// checked first, service proxy started automatically) or restores the original
    /// settings when already applied / a backup is pending.
    /// </summary>
    public RelayCommand ToggleSystemProxyCommand { get; }

    /// <summary>
    /// VELO-54 restore-only command (tray "Restore original settings"): recovers the backed-up
    /// original WinINET settings without the enable consent flow — recovery is never blocked
    /// by a dialog. Enabled only when a restore is meaningful (applied or pending backup).
    /// </summary>
    public RelayCommand RestoreSystemProxyCommand { get; }

    // ---- Service / acceleration state -------------------------------------------------

    public ServiceAvailability ServiceAvailability => _snapshot.Availability;

    public string ServiceStatusText => _loc.Get(_snapshot.Availability switch
    {
        Services.ServiceAvailability.Connected => "Service.Connected",
        Services.ServiceAvailability.Connecting => "Service.Connecting",
        Services.ServiceAvailability.Error => "Service.Error",
        _ => "Service.Unavailable",
    });

    /// <summary>Service detail text, defaulting to the "not implemented yet" note when unavailable.</summary>
    public string ServiceDetail => _snapshot.Detail
        ?? (_snapshot.Availability == Services.ServiceAvailability.Unavailable
            ? _loc.Get("Service.NotImplementedDetail")
            : string.Empty);

    public bool IsServiceConnected => _snapshot.HasLiveStatistics;

    public bool IsAccelerationActive => _snapshot.IsAccelerationActive;

    public string AccelerationStateText => _loc.Get(
        _snapshot.Availability == Services.ServiceAvailability.Connected
            ? (_snapshot.IsAccelerationActive ? "State.Active" : "State.Inactive")
            : "State.Unknown");

    // ---- Aggregate figures ------------------------------------------------------------

    public int CandidateNicCount
    {
        get => _candidateNicCount;
        private set => SetProperty(ref _candidateNicCount, value);
    }

    public string StrategyText => _snapshot.Statistics?.Strategy ?? "—";

    public int ConnectionCount => _snapshot.Statistics?.Established ?? 0;

    public string TotalSentText => _snapshot.Statistics is { } s
        ? DisplayFormat.Bytes(s.TotalBytesSent + ProxyDirectBytesSent)
        : _loc.Get("Stats.Unavailable");

    public string TotalReceivedText => _snapshot.Statistics is { } s
        ? DisplayFormat.Bytes(s.TotalBytesReceived + ProxyDirectBytesReceived)
        : _loc.Get("Stats.Unavailable");

    // EngineStatistics already includes accelerated proxy traffic. Direct proxy traffic is
    // intentionally kept outside the engine, so add only the direct counters here to avoid
    // double-counting NIC-pinned bytes while still showing LAN/VPN/Tailscale proxy activity.
    private long ProxyDirectBytesSent => _snapshot.Proxy?.DirectBytesUp ?? 0;
    private long ProxyDirectBytesReceived => _snapshot.Proxy?.DirectBytesDown ?? 0;

    public bool HasNics => Nics.Count > 0;

    public string MeasuredDisclaimer => _loc.Get("Disclaimer.Measured");

    // ---- Local proxy (VELO-31) ----------------------------------------------------------

    /// <summary>Loopback port the GUI asks the service to listen on.</summary>
    public int ProxyPort => _snapshot.Proxy is { Port: > 0 } p ? p.Port : LocalProxyOptions.DefaultPort;

    /// <summary>True when the connected service supports proxy control and a command can be sent now.</summary>
    public bool CanToggleProxy =>
        _proxyControl is not null
        && !_isProxyBusy
        && _snapshot.Availability == Services.ServiceAvailability.Connected
        && _snapshot.ProxyControlSupported;

    public bool IsProxyBusy
    {
        get => _isProxyBusy;
        private set
        {
            if (SetProperty(ref _isProxyBusy, value))
                RaiseProxyChanged();
        }
    }

    public bool IsProxyEnabled => _snapshot.Proxy?.Enabled ?? false;

    public bool IsProxyRunning => _snapshot.Proxy?.State == IpcProxyState.Running;

    public string ProxyStateText => _loc.Get(
        _snapshot.Availability != Services.ServiceAvailability.Connected ? "State.Unknown"
        : !_snapshot.ProxyControlSupported ? "Proxy.Unsupported"
        : _snapshot.Proxy?.State switch
        {
            IpcProxyState.Running => "Proxy.State.Running",
            IpcProxyState.WaitingForNics => "Proxy.State.WaitingForNics",
            IpcProxyState.Faulted => "Proxy.State.Faulted",
            _ => "Proxy.State.Disabled",
        });

    public string ProxyToggleText => _loc.Get(IsProxyEnabled ? "Proxy.Disable" : "Proxy.Enable");

    /// <summary>Listen endpoint while running (e.g. 127.0.0.1:18080), otherwise "—".</summary>
    public string ProxyEndpointText => _snapshot.Proxy?.ListenEndPoint ?? "—";

    /// <summary>Service-side reason for the proxy state (waiting/faulted/last failure).</summary>
    public string ProxyDetailText => _snapshot.Proxy?.Detail ?? string.Empty;

    /// <summary>Connection counters of the running proxy (counts, not a throughput claim).</summary>
    public string ProxyCountersText => _snapshot.Proxy is { } p && p.Enabled
        ? string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Proxy.Counters"),
            p.Accepted, p.Active, p.Accelerated, p.Direct, p.FallbackToDirect, p.Failed)
        : string.Empty;

    /// <summary>How to use the proxy; stresses that no Windows setting is changed.</summary>
    public string ProxyUsageHint => string.Format(System.Globalization.CultureInfo.InvariantCulture,
        _loc.Get("Proxy.UsageHint"), ProxyPort);

    /// <summary>Result of the last proxy command (error reason, or empty).</summary>
    public string ProxyMessage
    {
        get => _proxyMessage;
        private set => SetProperty(ref _proxyMessage, value);
    }

    /// <summary>
    /// Toggles the proxy. Enabling first asks the user via the confirm callback (explaining
    /// that only explicitly configured apps are affected and no Windows setting changes);
    /// declining, or having no way to ask, sends nothing. Never throws.
    /// </summary>
    public async Task ToggleProxyAsync()
    {
        if (!CanToggleProxy || _proxyControl is null) return;

        bool enable = !IsProxyEnabled;
        if (enable)
        {
            if (_confirm is null)
            {
                ProxyMessage = _loc.Get("Proxy.ConfirmUnavailable");
                return;
            }
            string message = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc.Get("Proxy.ConfirmMessage"), ProxyPort);
            if (!_confirm(_loc.Get("Proxy.ConfirmTitle"), message))
            {
                ProxyMessage = _loc.Get("Proxy.Declined");
                return;
            }
        }

        IsProxyBusy = true;
        ProxyMessage = string.Empty;
        try
        {
            ProxyCommandResult result = enable
                ? await _proxyControl.StartProxyAsync(ProxyPort)
                : await _proxyControl.StopProxyAsync();
            ProxyMessage = result.Success
                ? string.Empty
                : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Proxy.CommandFailed"), result.Error);

            // VELO-54: stopping the service proxy while the Windows system proxy still points
            // at it would leave browsers connecting to a dead port — restore the original
            // WinINET settings right away (the issue requires exact restore on stop). A failed
            // stop changes nothing here, keeping the two settings consistent.
            if (result.Success && !enable && IsSystemProxyApplied)
            {
                SystemProxyRestoreResult restore = _systemProxy!.Restore();
                RefreshSystemProxyStatus();
                ProxyMessage = restore.IsSuccess
                    ? _loc.Get("SysProxy.AutoRestoredOnStop")
                    : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), restore.Message);
            }
        }
        catch (Exception ex)
        {
            ProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Proxy.CommandFailed"), ex.Message);
        }
        finally
        {
            IsProxyBusy = false;
        }
    }

    // ---- Windows system proxy, one-click (VELO-54, ADR 0014) ----------------------------

    /// <summary>True when a system-proxy channel is wired (feature hidden without one).</summary>
    public bool HasSystemProxy => _systemProxy is not null;

    /// <summary>True when the VELOCIX proxy is currently the Windows user proxy (backup + live values match).</summary>
    public bool IsSystemProxyApplied => _systemProxyStatus?.IsApplied ?? false;

    /// <summary>True when a backup exists but the live settings were changed outside VELOCIX.</summary>
    public bool HasSystemProxyMismatchedBackup => _systemProxyStatus?.HasMismatchedBackup ?? false;

    /// <summary>True when a command can run now (channel wired and not busy).</summary>
    public bool CanToggleSystemProxy => _systemProxy is not null && !_isSystemProxyBusy;

    /// <summary>True when a restore is meaningful now (applied or a backup is pending, not busy).</summary>
    public bool CanRestoreSystemProxy =>
        _systemProxy is not null && !_isSystemProxyBusy &&
        (IsSystemProxyApplied || HasSystemProxyMismatchedBackup || _systemProxyStatus?.Backup is not null);

    public bool IsSystemProxyBusy
    {
        get => _isSystemProxyBusy;
        private set
        {
            if (SetProperty(ref _isSystemProxyBusy, value))
                RaiseSystemProxyChanged();
        }
    }

    public string SystemProxyToggleText => _loc.Get(IsSystemProxyApplied ? "SysProxy.Restore" : "SysProxy.Enable");

    /// <summary>Localized state line: not applied / applied (server) / conflict / mismatched backup / read error.</summary>
    public string SystemProxyStateText
    {
        get
        {
            if (_systemProxy is null) return _loc.Get("SysProxy.Unsupported");
            if (_systemProxyStatus is not { } s) return _loc.Get("SysProxy.NotApplied");
            if (s.ReadError is not null) return _loc.Get("SysProxy.ReadError");
            if (s.IsApplied)
                return string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    _loc.Get("SysProxy.Applied"), s.Backup?.AppliedServer ?? "127.0.0.1");
            if (s.HasMismatchedBackup) return _loc.Get("SysProxy.MismatchedBackup");
            if (s.Conflict.Kind != SystemProxyConflictKind.None) return _loc.Get("SysProxy.Conflict");
            return _loc.Get("SysProxy.NotApplied");
        }
    }

    /// <summary>Localized conflict explanation (with masked current values), or empty when none.</summary>
    public string SystemProxyConflictText
    {
        get
        {
            if (_systemProxyStatus is not { Conflict.Kind: not SystemProxyConflictKind.None } s) return string.Empty;
            string kindKey = s.Conflict.Kind switch
            {
                SystemProxyConflictKind.ExistingProxy => "SysProxy.Conflict.ExistingProxy",
                SystemProxyConflictKind.PacScript => "SysProxy.Conflict.PacScript",
                SystemProxyConflictKind.AutoDetectEnabled => "SysProxy.Conflict.AutoDetectEnabled",
                SystemProxyConflictKind.OrganizationPolicy => "SysProxy.Conflict.OrganizationPolicy",
                SystemProxyConflictKind.PerMachineProxyPolicy => "SysProxy.Conflict.PerMachineProxyPolicy",
                _ => string.Empty,
            };
            if (kindKey.Length == 0) return string.Empty;
            return string.IsNullOrEmpty(s.Conflict.Detail)
                ? _loc.Get(kindKey)
                : _loc.Get(kindKey) + " " + string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.Conflict.Detail"), s.Conflict.Detail);
        }
    }

    /// <summary>Current WinINET values (credential-masked) + backup summary, for the dashboard card.</summary>
    public string SystemProxyDetailText
    {
        get
        {
            if (_systemProxy is null || _systemProxyStatus is not { } s || s.ReadError is not null) return string.Empty;
            string current = _loc.Get("SysProxy.CurrentLabel") + ": " + s.Current;
            string backup = s.Backup is { } b
                ? _loc.Get("SysProxy.BackupLabel") + ": " +
                  string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.BackupSummary"),
                      b.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"), b.AppliedServer)
                : _loc.Get("SysProxy.BackupLabel") + ": " + _loc.Get("SysProxy.NoBackup");
            return current + "\n" + backup;
        }
    }

    /// <summary>Result of the last system-proxy operation (error reason, or empty).</summary>
    public string SystemProxyMessage
    {
        get => _systemProxyMessage;
        private set => SetProperty(ref _systemProxyMessage, value);
    }

    /// <summary>
    /// Warning shown while the system proxy is applied but the service proxy cannot serve it
    /// (service stopped/crashed, or the service proxy is not listening). Empty otherwise.
    /// </summary>
    public string SystemProxyWarningText
    {
        get
        {
            if (!IsSystemProxyApplied) return string.Empty;
            bool serviceServing = _snapshot.Availability == Services.ServiceAvailability.Connected
                && _snapshot.Proxy?.State == IpcProxyState.Running;
            return serviceServing ? string.Empty : _loc.Get("SysProxy.Warning.NotServing");
        }
    }

    /// <summary>Scope hint under the one-click button: what is and is not affected.</summary>
    public string SystemProxyUsageHint => _loc.Get("SysProxy.UsageHint");

    /// <summary>Multi-line localized diagnostics summary (tray "Diagnostic" action).</summary>
    public string BuildSystemProxyDiagnostics()
    {
        if (_systemProxy is null) return _loc.Get("SysProxy.Unsupported");
        SystemProxyStatus s = _systemProxy.GetStatus();

        var lines = new List<string>
        {
            SystemProxyStateText,
            _loc.Get("SysProxy.CurrentLabel") + ": " + (s.ReadError ?? s.Current.ToString()),
        };
        if (s.Conflict.Kind != SystemProxyConflictKind.None && !string.IsNullOrEmpty(SystemProxyConflictText))
            lines.Add(SystemProxyConflictText);

        OrganizationPolicyState policy = s.Policy;
        lines.Add(_loc.Get("SysProxy.Diagnostics.Policy") + ": " +
            (policy.HasProxyRelatedValues
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.Diagnostics.PolicyValues"),
                    string.Join(", ", policy.ProxyRelatedValues))
                : _loc.Get("SysProxy.Diagnostics.PolicyNone")));

        lines.Add(s.Backup is { } b
            ? _loc.Get("SysProxy.BackupLabel") + ": " +
              string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.BackupSummary"),
                  b.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), b.AppliedServer)
            : _loc.Get("SysProxy.BackupLabel") + ": " + _loc.Get("SysProxy.NoBackup"));
        lines.Add(_loc.Get("SysProxy.BackupFileLabel") + ": " + _systemProxy.BackupFilePath);
        lines.Add(_loc.Get("SysProxy.LogFileLabel") + ": " + _systemProxy.LogFilePath);
        lines.Add(_loc.Get("SysProxy.Diagnostics.Service") + ": " + ServiceStatusText + " / " + ProxyStateText);
        if (!string.IsNullOrEmpty(SystemProxyWarningText))
            lines.Add(SystemProxyWarningText);
        return string.Join("\n", lines);
    }

    /// <summary>Re-reads the system-proxy state from the channel (never throws).</summary>
    public void RefreshSystemProxyStatus()
    {
        if (_systemProxy is null) return;
        _systemProxyStatus = _systemProxy.GetStatus();
        RaiseSystemProxyChanged();
    }

    /// <summary>
    /// One-click enable / restore (VELO-54). Enable: refuses on conflict BEFORE asking for
    /// consent (the current values are shown instead), then consent (scope + restore
    /// behaviour), then starts the service proxy if needed, then applies + verifies.
    /// Restore: direct (recovery must not be blocked by a dialog). Never throws.
    /// </summary>
    public async Task ToggleSystemProxyAsync()
    {
        if (!CanToggleSystemProxy || _systemProxy is null) return;

        RefreshSystemProxyStatus();
        bool enable = !IsSystemProxyApplied;
        SystemProxyStatus status = _systemProxyStatus ?? new SystemProxyStatus(
            WinINETProxySnapshot.Empty, OrganizationPolicyState.Unknown, SystemProxyConflict.None, Backup: null);

        if (enable)
        {
            // Conflict first: never ask for consent to do something that will be refused,
            // and always show the user what is currently set (issue: "stop safely with
            // current values shown").
            if (status.Conflict.Kind != SystemProxyConflictKind.None)
            {
                SystemProxyMessage = SystemProxyConflictText;
                return;
            }

            if (_confirm is null)
            {
                SystemProxyMessage = _loc.Get("SysProxy.ConfirmUnavailable");
                return;
            }

            string message = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc.Get("SysProxy.ConsentMessage"), ProxyPort);
            if (!_confirm(_loc.Get("SysProxy.ConsentTitle"), message))
            {
                SystemProxyMessage = _loc.Get("SysProxy.Declined");
                return;
            }

            // The service must be connected and proxy-capable before any Windows
            // setting is touched — otherwise the system proxy would point at a dead port.
            if (_snapshot.Availability != Services.ServiceAvailability.Connected || !_snapshot.ProxyControlSupported)
            {
                SystemProxyMessage = _loc.Get("SysProxy.ServiceNotRunning");
                return;
            }

            // One-click means the browser path must actually work after the click: make sure
            // the service proxy is LISTENING on the port the system proxy will point at
            // (WaitingForNics / Faulted / Disabled are not listening). If it cannot be
            // started, refuse before touching any Windows setting.
            if (_proxyControl is not null && !IsProxyRunning)
            {
                IsSystemProxyBusy = true;
                try
                {
                    ProxyCommandResult start = await _proxyControl.StartProxyAsync(ProxyPort);
                    if (!start.Success)
                    {
                        SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                            _loc.Get("SysProxy.ServiceStartFailed"), start.Error);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        _loc.Get("SysProxy.ServiceStartFailed"), ex.Message);
                    return;
                }
                finally
                {
                    IsSystemProxyBusy = false;
                }
            }
        }

        IsSystemProxyBusy = true;
        SystemProxyMessage = string.Empty;
        try
        {
            if (enable)
            {
                SystemProxyApplyResult result = _systemProxy.Apply(ProxyPort);
                SystemProxyMessage = result.Outcome switch
                {
                    SystemProxyApplyOutcome.Applied => string.Empty,
                    SystemProxyApplyOutcome.Conflict => result.Conflict is { } c
                        ? ConflictText(c)
                        : _loc.Get("SysProxy.Conflict"),
                    SystemProxyApplyOutcome.PendingRestore => _loc.Get("SysProxy.PendingRestoreMessage"),
                    _ => string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), result.Message),
                };
            }
            else
            {
                SystemProxyRestoreResult result = _systemProxy.Restore();
                SystemProxyMessage = result.Outcome switch
                {
                    SystemProxyRestoreOutcome.Restored => string.Empty,
                    SystemProxyRestoreOutcome.NothingToRestore => string.Empty,
                    _ => string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), result.Message),
                };
            }
        }
        catch (Exception ex)
        {
            SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), ex.Message);
        }
        finally
        {
            IsSystemProxyBusy = false;
            RefreshSystemProxyStatus();
        }
    }

    /// <summary>
    /// VELO-54 restore-only action (tray "Restore original settings"): restores the backed-up
    /// original WinINET settings directly — no consent dialog, recovery is never blocked.
    /// </summary>
    public async Task RestoreSystemProxyAsync()
    {
        if (!CanRestoreSystemProxy || _systemProxy is null) return;

        IsSystemProxyBusy = true;
        SystemProxyMessage = string.Empty;
        try
        {
            SystemProxyRestoreResult result = _systemProxy.Restore();
            SystemProxyMessage = result.Outcome switch
            {
                SystemProxyRestoreOutcome.Restored => string.Empty,
                SystemProxyRestoreOutcome.NothingToRestore => string.Empty,
                _ => string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), result.Message),
            };
        }
        catch (Exception ex)
        {
            SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), ex.Message);
        }
        finally
        {
            IsSystemProxyBusy = false;
            RefreshSystemProxyStatus();
        }
    }

    /// <summary>
    /// VELO-54 startup recovery: offers to restore settings a previous session left applied
    /// (crash / service stop / GUI closed), and warns when the live settings were changed
    /// outside VELOCIX while a backup is pending (never overwrites those). Uses the same
    /// confirm callback as the enable consent; without one it only records a message.
    /// </summary>
    public async Task HandleStartupSystemProxyAsync()
    {
        if (_systemProxy is null) return;
        RefreshSystemProxyStatus();
        if (_systemProxyStatus is not { } s) return;

        if (s.ReadError is not null)
        {
            SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc.Get("SysProxy.ReadErrorMessage"), s.ReadError);
            return;
        }

        if (s.IsApplied && s.Backup is { } backup)
        {
            if (_confirm is null)
            {
                SystemProxyMessage = _loc.Get("SysProxy.StartupAppliedNoDialog");
                return;
            }
            string message = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc.Get("SysProxy.StartupAppliedMessage"), backup.AppliedServer,
                backup.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
            bool restore = _confirm(_loc.Get("SysProxy.StartupAppliedTitle"), message);
            if (restore)
            {
                IsSystemProxyBusy = true;
                try
                {
                    SystemProxyRestoreResult result = _systemProxy.Restore();
                    SystemProxyMessage = result.IsSuccess
                        ? string.Empty
                        : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), result.Message);
                }
                catch (Exception ex)
                {
                    SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), ex.Message);
                }
                finally
                {
                    IsSystemProxyBusy = false;
                    RefreshSystemProxyStatus();
                }
            }
            return;
        }

        if (s.HasMismatchedBackup)
            SystemProxyMessage = _loc.Get("SysProxy.MismatchedBackupMessage");
    }

    private string ConflictText(SystemProxyConflict conflict)
    {
        string kindKey = conflict.Kind switch
        {
            SystemProxyConflictKind.ExistingProxy => "SysProxy.Conflict.ExistingProxy",
            SystemProxyConflictKind.PacScript => "SysProxy.Conflict.PacScript",
            SystemProxyConflictKind.AutoDetectEnabled => "SysProxy.Conflict.AutoDetectEnabled",
            SystemProxyConflictKind.OrganizationPolicy => "SysProxy.Conflict.OrganizationPolicy",
            SystemProxyConflictKind.PerMachineProxyPolicy => "SysProxy.Conflict.PerMachineProxyPolicy",
            _ => "SysProxy.Conflict",
        };
        return string.IsNullOrEmpty(conflict.Detail)
            ? _loc.Get(kindKey)
            : _loc.Get(kindKey) + " " + string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.Conflict.Detail"), conflict.Detail);
    }

    /// <summary>Raises every system-proxy bound property (and the toggle's CanExecute).</summary>
    private void RaiseSystemProxyChanged()
    {
        OnPropertyChanged(nameof(SystemProxyStateText));
        OnPropertyChanged(nameof(SystemProxyConflictText));
        OnPropertyChanged(nameof(SystemProxyDetailText));
        OnPropertyChanged(nameof(SystemProxyWarningText));
        OnPropertyChanged(nameof(SystemProxyToggleText));
        OnPropertyChanged(nameof(IsSystemProxyApplied));
        OnPropertyChanged(nameof(HasSystemProxyMismatchedBackup));
        OnPropertyChanged(nameof(CanToggleSystemProxy));
        OnPropertyChanged(nameof(CanRestoreSystemProxy));
        ToggleSystemProxyCommand.RaiseCanExecuteChanged();
        RestoreSystemProxyCommand.RaiseCanExecuteChanged();
    }

    // ---- Behaviour --------------------------------------------------------------------

    /// <summary>Reloads the NIC inventory, re-reads the system-proxy state and re-applies the current service snapshot.</summary>
    public void Refresh()
    {
        IReadOnlyList<NicDisplay> all = _inventory.GetAll();

        foreach (NicRowViewModel old in Nics)
            old.Dispose();
        Nics.Clear();
        foreach (NicDisplay nic in all)
            Nics.Add(new NicRowViewModel(nic, _loc));

        CandidateNicCount = all.Count(n => n.IsCandidate);
        RefreshSystemProxyStatus();
        ApplySnapshot(_snapshot);
        OnPropertyChanged(nameof(HasNics));
    }

    private void OnServiceSnapshotChanged(object? sender, ServiceSnapshot snapshot)
        => _dispatch(() => ApplySnapshot(snapshot));

    private void ApplySnapshot(ServiceSnapshot snapshot)
    {
        _snapshot = snapshot;

        Dictionary<string, NicStatistics> byNic = snapshot.Statistics is { } stats
            ? stats.PerNic.ToDictionary(n => n.NicName, StringComparer.Ordinal)
            : new Dictionary<string, NicStatistics>(StringComparer.Ordinal);

        foreach (NicRowViewModel row in Nics)
            row.UpdateStatistics(byNic.TryGetValue(row.Name, out NicStatistics? s) ? s : null);

        EvaluateServiceLost(snapshot);
        RaiseSnapshotDrivenChanged();
    }

    /// <summary>
    /// VELO-54 "exact restore on service stop": while the Windows system proxy is applied,
    /// the service disappearing (stopped / crashed / uninstalled) would leave browsers
    /// pointing at a dead loopback port. After <see cref="_serviceLostRestoreThreshold"/>
    /// consecutive non-connected snapshots (~15 s at the default 5 s poll, so a transient
    /// service restart does not flap) the original WinINET settings are restored exactly
    /// once, with a message. Connected snapshots reset the counter; an applied-but-not-
    /// listening service proxy (WaitingForNics etc.) only warns (see SystemProxyWarningText)
    /// because those states are transient and recoverable.
    /// </summary>
    private void EvaluateServiceLost(ServiceSnapshot snapshot)
    {
        if (_systemProxy is null || !IsSystemProxyApplied)
        {
            _serviceLostSnapshots = 0;
            _autoRestoredOnServiceLoss = false; // a fresh apply cycle may auto-restore again
            return;
        }

        if (_autoRestoredOnServiceLoss) return;

        if (snapshot.Availability == Services.ServiceAvailability.Connected)
        {
            _serviceLostSnapshots = 0;
            return;
        }

        _serviceLostSnapshots++;
        if (_serviceLostSnapshots < _serviceLostRestoreThreshold) return;

        _autoRestoredOnServiceLoss = true;
        _serviceLostSnapshots = 0;
        try
        {
            SystemProxyRestoreResult result = _systemProxy.Restore();
            RefreshSystemProxyStatus();
            SystemProxyMessage = result.IsSuccess
                ? _loc.Get("SysProxy.AutoRestoredOnServiceStop")
                : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), result.Message);
            if (!result.IsSuccess)
                _autoRestoredOnServiceLoss = false; // keep retrying while the service stays gone
        }
        catch (Exception ex)
        {
            _autoRestoredOnServiceLoss = false;
            SystemProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("SysProxy.OperationFailed"), ex.Message);
        }
    }

    private void RaiseSnapshotDrivenChanged()
    {
        OnPropertyChanged(nameof(ServiceAvailability));
        OnPropertyChanged(nameof(ServiceStatusText));
        OnPropertyChanged(nameof(ServiceDetail));
        OnPropertyChanged(nameof(IsServiceConnected));
        OnPropertyChanged(nameof(IsAccelerationActive));
        OnPropertyChanged(nameof(AccelerationStateText));
        OnPropertyChanged(nameof(StrategyText));
        OnPropertyChanged(nameof(ConnectionCount));
        OnPropertyChanged(nameof(TotalSentText));
        OnPropertyChanged(nameof(TotalReceivedText));
        OnPropertyChanged(nameof(SystemProxyWarningText)); // depends on the snapshot (service serving?)
        RaiseProxyChanged();
    }

    private void RaiseProxyChanged()
    {
        OnPropertyChanged(nameof(ProxyPort));
        OnPropertyChanged(nameof(CanToggleProxy));
        OnPropertyChanged(nameof(IsProxyEnabled));
        OnPropertyChanged(nameof(IsProxyRunning));
        OnPropertyChanged(nameof(ProxyStateText));
        OnPropertyChanged(nameof(ProxyToggleText));
        OnPropertyChanged(nameof(ProxyEndpointText));
        OnPropertyChanged(nameof(ProxyDetailText));
        OnPropertyChanged(nameof(ProxyCountersText));
        OnPropertyChanged(nameof(ProxyUsageHint));
        ToggleProxyCommand.RaiseCanExecuteChanged();
    }

    private void RaiseLocalizedTextChanged()
    {
        OnPropertyChanged(nameof(ServiceStatusText));
        OnPropertyChanged(nameof(ServiceDetail));
        OnPropertyChanged(nameof(AccelerationStateText));
        OnPropertyChanged(nameof(TotalSentText));
        OnPropertyChanged(nameof(TotalReceivedText));
        OnPropertyChanged(nameof(MeasuredDisclaimer));
        RaiseProxyChanged();
        RaiseSystemProxyChanged();
    }

    public void Dispose()
    {
        _service.SnapshotChanged -= OnServiceSnapshotChanged;
        _loc.PropertyChanged -= _locHandler;
        foreach (NicRowViewModel row in Nics)
            row.Dispose();
    }
}
