using System.Collections.ObjectModel;
using System.ComponentModel;
using MultiLAN.Core.Engine;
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

    private ServiceSnapshot _snapshot;
    private int _candidateNicCount;

    /// <param name="dispatch">
    /// Marshals snapshot-driven updates onto the UI thread. Defaults to running inline (the
    /// right behaviour for tests); the WPF shell passes <c>Dispatcher.Invoke</c>.
    /// </param>
    public DashboardViewModel(
        INicInventory inventory,
        IServiceConnection service,
        ILocalizer localizer,
        Action<Action>? dispatch = null)
    {
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _dispatch = dispatch ?? (action => action());

        Nics = new ObservableCollection<NicRowViewModel>();
        RefreshCommand = new RelayCommand(Refresh);

        _snapshot = _service.Current;
        _service.SnapshotChanged += OnServiceSnapshotChanged;
        _locHandler = (_, _) => RaiseLocalizedTextChanged();
        _loc.PropertyChanged += _locHandler;

        Refresh();
    }

    public ILocalizer Localizer => _loc;

    public ObservableCollection<NicRowViewModel> Nics { get; }

    public RelayCommand RefreshCommand { get; }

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
        ? DisplayFormat.Bytes(s.TotalBytesSent)
        : _loc.Get("Stats.Unavailable");

    public string TotalReceivedText => _snapshot.Statistics is { } s
        ? DisplayFormat.Bytes(s.TotalBytesReceived)
        : _loc.Get("Stats.Unavailable");

    public bool HasNics => Nics.Count > 0;

    public string MeasuredDisclaimer => _loc.Get("Disclaimer.Measured");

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
    }

    private void RaiseLocalizedTextChanged()
    {
        OnPropertyChanged(nameof(ServiceStatusText));
        OnPropertyChanged(nameof(ServiceDetail));
        OnPropertyChanged(nameof(AccelerationStateText));
        OnPropertyChanged(nameof(TotalSentText));
        OnPropertyChanged(nameof(TotalReceivedText));
        OnPropertyChanged(nameof(MeasuredDisclaimer));
    }

    public void Dispose()
    {
        _service.SnapshotChanged -= OnServiceSnapshotChanged;
        _loc.PropertyChanged -= _locHandler;
        foreach (NicRowViewModel row in Nics)
            row.Dispose();
    }
}
