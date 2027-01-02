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
using MultiLAN.Presentation.Settings;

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
    private readonly INicSelectionConnection? _nicSelection;
    private readonly Func<string, string, bool>? _confirm;
    private readonly ProxyControlGate _gate;
    private (long Generation, int Port)? _waitingStart;
    private bool _disposed;

    private readonly ProcessUsageSampler _processUsage = new();

    private ServiceSnapshot _snapshot;
    private int _candidateNicCount;
    private int _detectedWiredLanCount;
    private bool _isProxyBusy;
    private string _proxyMessage = string.Empty;

    // VELO-56 NIC-selection draft state: the row checkboxes are a draft the user applies with
    // an explicit action; the service's reported selection (via snapshots) is the truth and
    // re-syncs the draft whenever there are no unapplied edits (or connectivity/support changed).
    private bool _selectionDirty;
    private bool _isSelectionBusy;
    private string _selectionMessage = string.Empty;
    private bool _hadSelectionSupport;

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
    /// <param name="browserAcceleration">
    /// The VELO-56 system-proxy onboarding (Windows proxy integration). Null where it is not
    /// supported (non-Windows, or no store wired) — the view hides the section rather than
    /// showing a control that cannot work.
    /// </param>
    /// <param name="nicSelection">
    /// NIC-selection write channel (VELO-56); null = use <paramref name="service"/> when it
    /// implements <see cref="INicSelectionConnection"/>, otherwise the selection controls stay
    /// disabled (an older service reports no selection and the GUI never implies one).
    /// </param>
    /// <param name="settings">Stored GUI settings (VELO-103); null = defaults, kept in memory only.</param>
    /// <param name="applyUpdateInterval">Changes how often <paramref name="service"/> is polled.</param>
    /// <param name="pickExecutable">File dialog for the per-application rules; null = typing only.</param>
    /// <param name="gate">
    /// The shared GUI proxy-control gate (VELO-291 review P2-2) serializing this toggle
    /// against the tray's stop-only coordinator; null = a private gate (nothing else to
    /// serialize against).
    /// </param>
    public DashboardViewModel(
        INicInventory inventory,
        IServiceConnection service,
        ILocalizer localizer,
        Action<Action>? dispatch = null,
        IProxyControlConnection? proxyControl = null,
        Func<string, string, bool>? confirm = null,
        BrowserAccelerationViewModel? browserAcceleration = null,
        INicSelectionConnection? nicSelection = null,
        GuiSettingsSession? settings = null,
        Action<TimeSpan>? applyUpdateInterval = null,
        Func<string?>? pickExecutable = null,
        Action<Action>? defer = null,
        GuiStartupRegistration? startupRegistration = null,
        ProxyControlGate? gate = null)
    {
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _dispatch = dispatch ?? (action => action());
        BrowserAcceleration = browserAcceleration;
        Throughput = new ThroughputViewModel(_loc);
        settings ??= new GuiSettingsSession();
        Settings = new SettingsViewModel(settings, _loc, interval =>
        {
            Throughput.SetUpdateInterval(interval);
            applyUpdateInterval?.Invoke(interval);
        }, startupRegistration);
        AppRules = new AppRulesViewModel(service as IAppRulesConnection, _loc, pickExecutable, confirm, defer);
        EngineStrategy = new EngineStrategyViewModel(service as IEngineStrategyConnection, _loc, confirm);
        MiniMonitor = new MiniMonitorViewModel(settings);

        Nics = new ObservableCollection<NicRowViewModel>();
        RefreshCommand = new RelayCommand(Refresh);
        _proxyControl = proxyControl ?? service as IProxyControlConnection;
        _nicSelection = nicSelection ?? service as INicSelectionConnection;
        _confirm = confirm;
        _gate = gate ?? new ProxyControlGate();
        ToggleProxyCommand = new RelayCommand(() => _ = ToggleProxyAsync(), () => CanToggleProxy);
        ApplyNicSelectionCommand = new RelayCommand(() => _ = ApplyNicSelectionAsync(), () => CanApplyNicSelection);
        UseAutoNicSelectionCommand = new RelayCommand(() => _ = ApplyAutoNicSelectionAsync(), () => CanUseAutoNicSelection);

        _snapshot = _service.Current;
        _service.SnapshotChanged += OnServiceSnapshotChanged;
        _locHandler = (_, _) => RaiseLocalizedTextChanged();
        _loc.PropertyChanged += _locHandler;

        Refresh();
    }

    public ILocalizer Localizer => _loc;

    /// <summary>The VELO-56 browser-acceleration onboarding, or null when unsupported/not wired.</summary>
    public BrowserAccelerationViewModel? BrowserAcceleration { get; }

    /// <summary>Measured per-NIC and total rates with the real-time chart (VELO-99).</summary>
    public ThroughputViewModel Throughput { get; }

    /// <summary>Display preferences and GUI startup registration.</summary>
    public SettingsViewModel Settings { get; }

    /// <summary>Per-application routing rules (VELO-103).</summary>
    public AppRulesViewModel AppRules { get; }

    /// <summary>The balancing strategy in use and the one saved for the next service start (VELO-295).</summary>
    public EngineStrategyViewModel EngineStrategy { get; }

    /// <summary>Mini monitor window state (VELO-103).</summary>
    public MiniMonitorViewModel MiniMonitor { get; }

    /// <summary>True when the browser-acceleration section should be shown.</summary>
    public bool HasBrowserAcceleration => BrowserAcceleration is not null;

    public ObservableCollection<NicRowViewModel> Nics { get; }

    public RelayCommand RefreshCommand { get; }

    /// <summary>Enables (after confirmation) or disables the service-hosted local proxy.</summary>
    public RelayCommand ToggleProxyCommand { get; }

    /// <summary>
    /// Applies the drafted NIC selection (the checked candidate rows) to the service (VELO-56).
    /// Only shapes <b>new</b> connections; established connections are never migrated.
    /// </summary>
    public RelayCommand ApplyNicSelectionCommand { get; }

    /// <summary>Returns the service to automatic NIC selection (every candidate NIC) (VELO-56).</summary>
    public RelayCommand UseAutoNicSelectionCommand { get; }

    // ---- Service / acceleration state -------------------------------------------------

    public ServiceAvailability ServiceAvailability => _snapshot.Availability;

    public string ServiceStatusText => _loc.Get(_snapshot.Availability switch
    {
        Services.ServiceAvailability.Connected => "Service.Connected",
        Services.ServiceAvailability.Connecting => "Service.Connecting",
        Services.ServiceAvailability.Error => "Service.Error",
        _ => "Service.Unavailable",
    });

    /// <summary>Service diagnostic, with a localized fallback when disconnected without a reason.</summary>
    public string ServiceDetail => _snapshot.Availability == Services.ServiceAvailability.Unavailable
        && string.IsNullOrWhiteSpace(_snapshot.Detail)
            ? _loc.Get("Service.DisconnectedDetail")
            : _snapshot.Detail ?? string.Empty;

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

    /// <summary>
    /// Physical wired LAN adapters in the local inventory, including ones that are not candidates
    /// (link down, no address). Changes only at startup and refresh; <see cref="CandidateNicCount"/>
    /// also follows the service's live view.
    /// </summary>
    public int DetectedWiredLanCount
    {
        get => _detectedWiredLanCount;
        private set => SetProperty(ref _detectedWiredLanCount, value);
    }

    public string StrategyText => _snapshot.Statistics?.Strategy ?? "—";

    public int ConnectionCount => _snapshot.Statistics?.Established ?? 0;

    public string TotalSentText => _snapshot.Statistics is { } s
        ? DisplayFormat.Bytes(s.TotalBytesSent + ProxyDirectBytesSent)
        : _loc.Get("Stats.Unavailable");

    public string TotalReceivedText => _snapshot.Statistics is { } s
        ? DisplayFormat.Bytes(s.TotalBytesReceived + ProxyDirectBytesReceived)
        : _loc.Get("Stats.Unavailable");

    /// <summary>
    /// Average OS-measured TCP RTT across the engine's connections (VELO-102). Direct proxy
    /// connections do not go through the engine and are not included.
    /// </summary>
    public string TcpRttText => _snapshot.Statistics is { } s
        ? DisplayFormat.TcpRttOrNull(s.AverageTcpRtt, s.TcpRttSamples) ?? _loc.Get("Value.NotMeasured")
        : _loc.Get("Stats.Unavailable");

    /// <summary>CPU use of the service process, 100% = all logical processors.</summary>
    public string CpuUsageText => ResourceText(_processUsage.CpuPercent is { } percent ? DisplayFormat.Percent(percent) : null);

    /// <summary>Working set of the service process.</summary>
    public string MemoryUsageText => ResourceText(_processUsage.WorkingSetBytes is { } bytes ? DisplayFormat.Bytes(bytes) : null);

    private string ResourceText(string? measured) => measured
        ?? _loc.Get(_snapshot.Availability == Services.ServiceAvailability.Connected ? "Value.NotMeasured" : "Stats.Unavailable");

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
    /// declining, or having no way to ask, sends nothing. The IPC command itself runs on the
    /// shared proxy-control gate (VELO-291 review P2-2), so a dashboard toggle and a tray
    /// stop are never in flight at the same time — whichever reaches the gate first owns it
    /// until its command completes. IsProxyBusy is set before the gate wait (review P2,
    /// round 2), so repeated clicks during the wait cannot queue duplicate toggles.
    /// Never throws.
    /// </summary>
    public async Task ToggleProxyAsync()
    {
        if (!CanToggleProxy || _proxyControl is null) return;

        bool enable = !IsProxyEnabled;
        int port = ProxyPort;
        long mark = enable ? _gate.StopGeneration : _gate.BeginStop();
        _waitingStart = null;
        if (enable)
        {
            if (_confirm is null)
            {
                ProxyMessage = _loc.Get("Proxy.ConfirmUnavailable");
                return;
            }
            string message = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc.Get("Proxy.ConfirmMessage"), port);
            if (!_confirm(_loc.Get("Proxy.ConfirmTitle"), message))
            {
                ProxyMessage = _loc.Get("Proxy.Declined");
                return;
            }
        }

        // The direction was decided at click time; the gate only serializes the two commands.
        // VELO-291 review P2 (round 2): IsProxyBusy is set BEFORE the gate acquisition, so the
        // double-click guard (CanToggleProxy) is already effective while a toggle waits on the
        // gate — repeated clicks during the wait can never queue duplicate same-direction
        // toggles. Cleared in the finally so the early-return paths inside the gate cannot
        // wedge the toggle busy.
        IsProxyBusy = true;
        try
        {
            await _gate.RunAsync(async () =>
            {
                // State may have changed while waiting for the gate (a tray stop could have
                // landed in between). Only re-check what the gate could have invalidated;
                // never re-read IsProxyEnabled — the user confirmed this direction.
                if (_snapshot.Availability != Services.ServiceAvailability.Connected)
                {
                    ProxyMessage = _loc.Get("State.Unknown");
                    return;
                }
                if (!_snapshot.ProxyControlSupported)
                {
                    ProxyMessage = _loc.Get("Proxy.Unsupported");
                    return;
                }

                ProxyMessage = string.Empty;
                try
                {
                    if (enable && (_disposed || mark != _gate.StopGeneration)) return;
                    ProxyCommandResult result = enable
                        ? await _proxyControl.StartProxyAsync(port)
                        : await _proxyControl.StopProxyAsync();
                    if (enable && result.Success && BrowserAcceleration is not null &&
                        result.Status is { Enabled: true } status && status.Port == port &&
                        status.State is IpcProxyState.Running or IpcProxyState.WaitingForNics &&
                        mark == _gate.StopGeneration && !_disposed)
                    {
                        _waitingStart = (mark, port);
                        ProxyMessage = ApplyPendingStart();
                        return;
                    }
                    ProxyMessage = result.Success
                        ? string.Empty
                        : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Proxy.CommandFailed"), result.Error);
                }
                catch (Exception ex)
                {
                    ProxyMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Proxy.CommandFailed"), ex.Message);
                }
                finally
                {
                    if (!enable && BrowserAcceleration is not null)
                    {
                        string error = BrowserAcceleration.RestoreOnStop();
                        if (error.Length != 0) ProxyMessage = error;
                    }
                }
            }).ConfigureAwait(true);
        }
        finally
        {
            IsProxyBusy = false;
        }
    }

    private string ApplyPendingStart()
    {
        if (_waitingStart is not { } pending || BrowserAcceleration is null) return string.Empty;
        if (!_disposed && pending.Generation == _gate.StopGeneration && IsServiceConnected &&
            _snapshot.Proxy is { Enabled: true } proxy && proxy.Port == pending.Port)
        {
            if (proxy.State == IpcProxyState.WaitingForNics) return string.Empty;
            if (proxy.State == IpcProxyState.Running && proxy.ListenEndPoint == $"127.0.0.1:{pending.Port}")
            {
                _waitingStart = null;
                return BrowserAcceleration.ApplyAfterStart(pending.Port);
            }
        }
        _waitingStart = null;
        return _loc.Get("BrowserAccel.GateBlocked");
    }

    // ---- NIC selection (VELO-56) -------------------------------------------------------------

    /// <summary>
    /// True when the connected service reports a NIC selection and this connection can send
    /// one: the controls are enabled only then — an older service (no selection in its
    /// <c>nics</c> response) never gets selection UI that implies a mode it does not have.
    /// </summary>
    public bool HasNicSelectionSupport => _snapshot.NicSelection is not null && _nicSelection is not null;

    /// <summary>The service's currently reported selection, or null (unknown/not supported).</summary>
    public IpcNicSelection? NicSelection => _snapshot.NicSelection;

    /// <summary>Localized one-line state of the service's selection (automatic / explicit + names).</summary>
    public string NicSelectionStateText
    {
        get
        {
            if (!HasNicSelectionSupport) return string.Empty;
            return _snapshot.NicSelection!.Mode == IpcNicSelectionMode.Auto
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Nic.Selection.StateAuto"), CandidateNicCount)
                : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Nic.Selection.StateExplicit"),
                    string.Join(", ", _snapshot.NicSelection.Names));
        }
    }

    /// <summary>
    /// Warning about selected NICs that are not currently usable (disconnected/removed/no
    /// usable IPv4) — they stay selected and rejoin automatically; empty when nothing to warn.
    /// </summary>
    public string NicSelectionWarning
    {
        get
        {
            if (_snapshot.NicSelection is not { Mode: IpcNicSelectionMode.Explicit } sel) return string.Empty;
            if (sel.ActiveNames.Count == 0)
                return _loc.Get("Nic.Selection.NoneActiveWarning");
            if (sel.UnavailableNames.Count > 0)
                return string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Nic.Selection.UnavailableWarning"),
                    string.Join(", ", sel.UnavailableNames));
            return string.Empty;
        }
    }

    /// <summary>
    /// Localized hint shown when the service is connected but does not report a NIC selection
    /// (older service); empty otherwise. The GUI never implies a selection mode the service
    /// does not have.
    /// </summary>
    public string NicSelectionUnsupportedText
        => IsServiceConnected && !HasNicSelectionSupport ? _loc.Get("Nic.Selection.Unsupported") : string.Empty;

    /// <summary>True when the draft checkboxes differ from the service's reported selection.</summary>
    public bool HasPendingSelectionChange => _selectionDirty;

    /// <summary>Result of the last selection command (error reason, or empty).</summary>
    public string NicSelectionMessage
    {
        get => _selectionMessage;
        private set => SetProperty(ref _selectionMessage, value);
    }

    public bool IsSelectionBusy
    {
        get => _isSelectionBusy;
        private set
        {
            if (SetProperty(ref _isSelectionBusy, value))
                RaiseSelectionChanged();
        }
    }

    /// <summary>Can apply the draft: supported, idle, unapplied edits exist, and ≥1 NIC is checked.</summary>
    public bool CanApplyNicSelection =>
        HasNicSelectionSupport && !_isSelectionBusy && _selectionDirty && SelectedCandidateCount >= 1;

    /// <summary>Can return to automatic mode: supported, idle, and not already (cleanly) automatic.</summary>
    public bool CanUseAutoNicSelection =>
        HasNicSelectionSupport
        && !_isSelectionBusy
        && (_snapshot.NicSelection?.Mode != IpcNicSelectionMode.Auto || _selectionDirty);

    private int SelectedCandidateCount
    {
        get
        {
            int count = 0;
            foreach (NicRowViewModel row in Nics)
                if (row.IsExplicitlySelectable && row.IsChecked) count++;
            return count;
        }
    }

    /// <summary>
    /// Applies the drafted selection (checked candidate NICs) to the service. Never throws;
    /// failures surface in <see cref="NicSelectionMessage"/> and the draft is kept for retry.
    /// </summary>
    public async Task ApplyNicSelectionAsync()
    {
        if (!CanApplyNicSelection || _nicSelection is null) return;

        var names = new List<string>();
        foreach (NicRowViewModel row in Nics)
            if (row.IsExplicitlySelectable && row.IsChecked) names.Add(row.Name);

        if (names.Count == 0)
        {
            NicSelectionMessage = _loc.Get("Nic.Selection.ApplyBlocked");
            return;
        }

        await RunSelectionCommandAsync(() => _nicSelection.SelectNicsAsync(names));
    }

    /// <summary>Returns the service to automatic selection (every candidate NIC). Never throws.</summary>
    public async Task ApplyAutoNicSelectionAsync()
    {
        if (!CanUseAutoNicSelection || _nicSelection is null) return;
        await RunSelectionCommandAsync(() => _nicSelection.SelectNicsAsync(Array.Empty<string>()));
    }

    private async Task RunSelectionCommandAsync(Func<Task<NicSelectionCommandResult>> send)
    {
        IsSelectionBusy = true;
        NicSelectionMessage = string.Empty;
        try
        {
            NicSelectionCommandResult result = await send();
            // On success, re-sync the rows from the newest snapshot: the service's confirmed
            // selection is the truth now, so the draft flag must not block that re-sync.
            if (result.Success)
            {
                _selectionDirty = false;
                SyncSelectionRowsFromSnapshot();
            }
            NicSelectionMessage = result.Success
                ? string.Empty
                : string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Nic.Selection.CommandFailed"), result.Error);
        }
        catch (Exception ex)
        {
            NicSelectionMessage = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                _loc.Get("Nic.Selection.CommandFailed"), ex.Message);
        }
        finally
        {
            IsSelectionBusy = false;
        }
    }

    private void OnRowSelectionCheckedChanged(object? sender, EventArgs e)
    {
        _selectionDirty = true;
        RaiseSelectionChanged();
    }

    /// <summary>
    /// Re-syncs the row checkboxes from the service's reported selection — but only when there
    /// are no unapplied user edits, or when selection support/connectivity just changed (a
    /// stale draft must not survive a service restart back into automatic mode).
    /// </summary>
    private void SyncSelectionRowsFromSnapshot()
    {
        bool support = HasNicSelectionSupport;
        if (support)
        {
            IpcNicSelection selection = _snapshot.NicSelection!;
            bool preserveDraft = _selectionDirty && _hadSelectionSupport;
            foreach (NicRowViewModel row in Nics)
            {
                if (preserveDraft && row.IsExplicitlySelectable) continue;
                bool checkedState = selection.Mode == IpcNicSelectionMode.Auto
                    ? row.IsCandidate
                    : row.IsExplicitlySelectable && ContainsName(selection.Names, row.Name);
                row.SetCheckedFromService(checkedState);
            }
            _selectionDirty = preserveDraft;
        }
        _hadSelectionSupport = support;
    }

    private static bool ContainsName(IReadOnlyList<string> names, string name)
    {
        foreach (string n in names)
            if (string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void RaiseSelectionChanged()
    {
        bool canEdit = HasNicSelectionSupport && !_isSelectionBusy;
        foreach (NicRowViewModel row in Nics)
            row.CanEditSelection = canEdit;

        OnPropertyChanged(nameof(HasNicSelectionSupport));
        OnPropertyChanged(nameof(NicSelectionStateText));
        OnPropertyChanged(nameof(NicSelectionWarning));
        OnPropertyChanged(nameof(HasPendingSelectionChange));
        OnPropertyChanged(nameof(CanApplyNicSelection));
        OnPropertyChanged(nameof(CanUseAutoNicSelection));
        ApplyNicSelectionCommand.RaiseCanExecuteChanged();
        UseAutoNicSelectionCommand.RaiseCanExecuteChanged();
    }

    // ---- Behaviour --------------------------------------------------------------------

    /// <summary>Reloads the NIC inventory and re-applies the current service snapshot.</summary>
    public void Refresh()
    {
        IReadOnlyList<NicDisplay> all = _inventory.GetAll();

        foreach (NicRowViewModel old in Nics)
            old.Dispose();
        Nics.Clear();
        foreach (NicDisplay nic in all)
        {
            var row = new NicRowViewModel(nic, _loc);
            row.CheckedChanged += OnRowSelectionCheckedChanged;
            Nics.Add(row);
        }

        // The rows were just rebuilt: any draft edits referenced the old row objects, so the
        // draft is dropped and the fresh rows sync from the service's reported selection.
        _selectionDirty = false;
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

        // Service-side NIC view (VELO-56): per-NIC health (link down / cooldown / rejoin) so
        // disconnect/recovery is visible per row; null when the service does not report it.
        IReadOnlyList<IpcNicInfo>? serviceNics = snapshot.ServiceNics;
        HashSet<string> virtualNics = VirtualNicNames(serviceNics);
        Throughput.Update(snapshot, virtualNics);
        _processUsage.Add(snapshot);
        foreach (NicRowViewModel row in Nics)
        {
            row.UpdateMeasuredRate(Throughput.LatestRate(row.Name));
            row.UpdateStatistics(
                byNic.TryGetValue(row.Name, out NicStatistics? s) ? s : null,
                snapshot.Availability == Services.ServiceAvailability.Connected);
            row.UpdateServiceNic(
                serviceNics is null ? null : FindServiceNic(serviceNics, row.Name),
                snapshot.NicSelection is { Mode: IpcNicSelectionMode.Explicit } selection
                    && ContainsName(selection.Names, row.Name));
        }

        CandidateNicCount = Nics.Count(row => row.IsCandidate);
        DetectedWiredLanCount = Nics.Count(row => row.Nic.IsPhysicalWiredLan);

        // The service's live view wins: the local inventory is only read at startup and refresh.
        AppRules.Update(snapshot, (serviceNics is null
                ? Nics.Where(row => row.IsExplicitlySelectable).Select(row => row.Name)
                : serviceNics.Where(nic => nic.IsCandidate || nic.IsExplicitlySelectable).Select(nic => nic.Name))
            .Where(name => !virtualNics.Contains(name))
            .ToList());

        EngineStrategy.Update(snapshot);

        // Re-sync the selection draft checkboxes from the service's reported selection (no-op
        // while the user has unapplied edits) and re-evaluate the browser-acceleration gate.
        SyncSelectionRowsFromSnapshot();
        BrowserAcceleration?.NotifyServiceStateChanged();
        if (_waitingStart is not null && snapshot.Proxy?.State != IpcProxyState.WaitingForNics)
            _ = _gate.RunAsync(() =>
            {
                if (_waitingStart is not null) ProxyMessage = ApplyPendingStart();
                return Task.CompletedTask;
            });

        RaiseSnapshotDrivenChanged();
    }

    /// <summary>Adapters that the local inventory or the service classifies as virtual/VPN.</summary>
    private HashSet<string> VirtualNicNames(IReadOnlyList<IpcNicInfo>? serviceNics)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (NicRowViewModel row in Nics)
            if (row.Nic.IsVirtual) names.Add(row.Name);
        foreach (IpcNicInfo nic in serviceNics ?? Array.Empty<IpcNicInfo>())
            if (nic.IsVirtual) names.Add(nic.Name);
        return names;
    }

    private static IpcNicInfo? FindServiceNic(IReadOnlyList<IpcNicInfo> nics, string name)
    {
        foreach (IpcNicInfo nic in nics)
            if (string.Equals(nic.Name, name, StringComparison.OrdinalIgnoreCase))
                return nic;
        return null;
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
        OnPropertyChanged(nameof(TcpRttText));
        OnPropertyChanged(nameof(CpuUsageText));
        OnPropertyChanged(nameof(MemoryUsageText));
        RaiseProxyChanged();
        RaiseSelectionChanged();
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
        OnPropertyChanged(nameof(TcpRttText));
        OnPropertyChanged(nameof(CpuUsageText));
        OnPropertyChanged(nameof(MemoryUsageText));
        OnPropertyChanged(nameof(MeasuredDisclaimer));
        RaiseProxyChanged();
        RaiseSelectionChanged();
    }

    public void Dispose()
    {
        _disposed = true;
        _waitingStart = null;
        _service.SnapshotChanged -= OnServiceSnapshotChanged;
        _loc.PropertyChanged -= _locHandler;
        BrowserAcceleration?.Dispose();
        Throughput.Dispose();
        Settings.Dispose();
        AppRules.Dispose();
        EngineStrategy.Dispose();
        MiniMonitor.Dispose();
        foreach (NicRowViewModel row in Nics)
            row.Dispose();
    }
}
