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
    private readonly Func<string, string, bool>? _confirm;

    private ServiceSnapshot _snapshot;
    private int _candidateNicCount;
    private bool _isProxyBusy;
    private string _proxyMessage = string.Empty;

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
    public DashboardViewModel(
        INicInventory inventory,
        IServiceConnection service,
        ILocalizer localizer,
        Action<Action>? dispatch = null,
        IProxyControlConnection? proxyControl = null,
        Func<string, string, bool>? confirm = null,
        BrowserAccelerationViewModel? browserAcceleration = null)
    {
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _dispatch = dispatch ?? (action => action());
        BrowserAcceleration = browserAcceleration;

        Nics = new ObservableCollection<NicRowViewModel>();
        RefreshCommand = new RelayCommand(Refresh);
        _proxyControl = proxyControl ?? service as IProxyControlConnection;
        _confirm = confirm;
        ToggleProxyCommand = new RelayCommand(() => _ = ToggleProxyAsync(), () => CanToggleProxy);

        _snapshot = _service.Current;
        _service.SnapshotChanged += OnServiceSnapshotChanged;
        _locHandler = (_, _) => RaiseLocalizedTextChanged();
        _loc.PropertyChanged += _locHandler;

        Refresh();
    }

    public ILocalizer Localizer => _loc;

    /// <summary>The VELO-56 browser-acceleration onboarding, or null when unsupported/not wired.</summary>
    public BrowserAccelerationViewModel? BrowserAcceleration { get; }

    /// <summary>True when the browser-acceleration section should be shown.</summary>
    public bool HasBrowserAcceleration => BrowserAcceleration is not null;

    public ObservableCollection<NicRowViewModel> Nics { get; }

    public RelayCommand RefreshCommand { get; }

    /// <summary>Enables (after confirmation) or disables the service-hosted local proxy.</summary>
    public RelayCommand ToggleProxyCommand { get; }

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

    // ---- Behaviour --------------------------------------------------------------------

    /// <summary>Reloads the NIC inventory and re-applies the current service snapshot.</summary>
    public void Refresh()
    {
        IReadOnlyList<NicDisplay> all = _inventory.GetAll();

        foreach (NicRowViewModel old in Nics)
            old.Dispose();
        Nics.Clear();
        foreach (NicDisplay nic in all)
            Nics.Add(new NicRowViewModel(nic, _loc));

        CandidateNicCount = all.Count(n => n.IsCandidate);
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

        RaiseSnapshotDrivenChanged();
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
    }

    public void Dispose()
    {
        _service.SnapshotChanged -= OnServiceSnapshotChanged;
        _loc.PropertyChanged -= _locHandler;
        BrowserAcceleration?.Dispose();
        foreach (NicRowViewModel row in Nics)
            row.Dispose();
    }
}
