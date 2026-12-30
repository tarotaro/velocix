using System.ComponentModel;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Health;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Formatting;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Throughput;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>
/// One NIC row on the dashboard: identity + OS-reported link speed (from service or local inventory)
/// and, when the service is connected, the live per-NIC transfer statistics and the
/// service-side health state (VELO-56: link down / cooldown / rejoin are visible per row).
/// The OS-reported link speed and the measured throughput are surfaced as separate fields so
/// the UI never conflates a reported capability with a measured result.
///
/// VELO-56 also gives candidate rows a selection checkbox for the service's NIC selection
/// (which NICs <b>new</b> connections may use). The checkbox is a draft the user applies with
/// an explicit action; the service's reported selection — not the draft — is the truth, and
/// the row is re-synced from it whenever the dashboard receives a newer snapshot.
/// </summary>
public sealed class NicRowViewModel : ObservableObject, IDisposable
{
    private readonly ILocalizer _loc;
    private readonly PropertyChangedEventHandler _locHandler;
    private NicStatistics? _stats;
    private bool _isServiceConnected;
    private ThroughputRate? _measuredRate;
    private IpcNicInfo? _serviceNic;
    private bool _isSelectedInService;
    private bool _canEditSelection;
    private bool _isChecked;
    private bool _suppressCheckedChanged;

    public NicRowViewModel(NicDisplay nic, ILocalizer localizer)
    {
        Nic = nic ?? throw new ArgumentNullException(nameof(nic));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        // Keep a reference to the handler so it can be detached; the localizer is typically an
        // app-wide singleton that would otherwise pin discarded rows across a Refresh.
        _locHandler = (_, _) => RaiseLocalizedTextChanged();
        _loc.PropertyChanged += _locHandler;
    }

    public NicDisplay Nic { get; }

    public string Name => Nic.Name;
    public string Description => Nic.Description;
    public string Address
    {
        get
        {
            var address = _serviceNic is null ? Nic.Address : _serviceNic.Address;
            return string.IsNullOrEmpty(address) ? "—" : address;
        }
    }
    public bool IsCandidate => _serviceNic?.IsCandidate ?? Nic.IsCandidate;

    /// <summary>True for wireless (802.11) adapters — displayed, still excluded by default policy.</summary>
    public bool IsWireless => Nic.IsWireless;

    /// <summary>
    /// True when the service would accept this NIC in an explicit selection. The service's
    /// live view wins: the local inventory is only read at startup/manual refresh, so it goes
    /// stale when Wi-Fi connects or drops, and an older service does not accept Wi-Fi at all.
    /// </summary>
    public bool IsExplicitlySelectable => IsCandidate
        || (_serviceNic?.IsExplicitlySelectable ?? Nic.IsExplicitlySelectable);

    /// <summary>Excluded by default policy and not opted in through an explicit selection.</summary>
    private bool ShowsAsExcluded => !IsCandidate && !(_isSelectedInService && Nic.IsWireless);

    /// <summary>OS-reported link speed, or a localized "unknown" when the OS did not report one.</summary>
    public string ReportedLinkSpeedText
        => DisplayFormat.LinkSpeedBitsPerSecondOrNull(
               _serviceNic?.LinkSpeedBitsPerSecond ?? Nic.ReportedLinkSpeedBitsPerSecond)
           ?? _loc.Get("Value.Unknown");

    /// <summary>
    /// Measured receive/send throughput of the latest sampling interval, or a localized "not
    /// measured" — deliberately distinct from the reported link speed above.
    /// </summary>
    public string MeasuredThroughputText => ThroughputViewModel.FormatRate(_loc, _measuredRate);

    public string StatusText
    {
        get
        {
            if (ShowsAsExcluded)
                return Nic.IsVirtual ? _loc.Get("Nic.Virtual") : _loc.Get("Nic.Excluded");

            // VELO-56: the service's health tracker decides eligibility for NEW connections;
            // surface it per row so a disconnected/cooled-down NIC is not shown as a plain
            // "candidate". Null health = the service does not track this NIC (no information),
            // never "unhealthy".
            return _serviceNic?.HealthState switch
            {
                NicHealthState.Stopped => _loc.Get("Nic.Health.Stopped"),
                NicHealthState.Revalidating => _loc.Get("Nic.Health.Revalidating"),
                NicHealthState.Degraded => _loc.Get("Nic.Health.Degraded"),
                _ => _loc.Get("Nic.Candidate"),
            };
        }
    }

    /// <summary>
    /// Diagnostic sub-line: the exclusion reason for excluded adapters, or the service's
    /// health reason for candidates the tracker flagged; empty when there is nothing to say.
    /// Raw service/Core diagnostics are shown as-is (English) — they are diagnostics, not UI copy.
    /// </summary>
    public string StatusDetailText
    {
        get
        {
            if (ShowsAsExcluded)
                return ExclusionReason.Length > 0
                    ? string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Nic.ExclusionReason"), ExclusionReason)
                    : string.Empty;
            return _serviceNic is { } n && n.HealthReason.Length > 0
                ? string.Format(System.Globalization.CultureInfo.InvariantCulture, _loc.Get("Nic.HealthReason"), n.HealthReason)
                : string.Empty;
        }
    }

    public string ExclusionReason => _serviceNic?.ExclusionReason ?? Nic.ExclusionReason;

    /// <summary>
    /// Label for a row without statistics: the service is not connected, or it is connected but
    /// reported none for this NIC (e.g. an excluded adapter). Neither is a measured 0.
    /// </summary>
    private string MissingStatisticsText => _loc.Get(_isServiceConnected ? "Stats.NotReported" : "Stats.Unavailable");

    /// <summary>Per-NIC bytes sent from live stats, or <see cref="MissingStatisticsText"/>.</summary>
    public string SentText => _stats is null ? MissingStatisticsText : DisplayFormat.Bytes(_stats.BytesSent);

    /// <summary>Per-NIC bytes received from live stats, or <see cref="MissingStatisticsText"/>.</summary>
    public string ReceivedText => _stats is null ? MissingStatisticsText : DisplayFormat.Bytes(_stats.BytesReceived);

    /// <summary>
    /// Average OS-measured TCP RTT of this NIC's connections (VELO-102), a localized "not
    /// measured" when the statistics carry no RTT, or <see cref="MissingStatisticsText"/>.
    /// Never filled in from the connect latency.
    /// </summary>
    public string TcpRttText => _stats is null
        ? MissingStatisticsText
        : DisplayFormat.TcpRttOrNull(_stats.AverageTcpRtt, _stats.TcpRttSamples) ?? _loc.Get("Value.NotMeasured");

    /// <summary>Connections currently established on this NIC (0 when no live stats).</summary>
    public int ConnectionsEstablished => _stats?.ConnectionsEstablished ?? 0;

    public bool HasLiveStatistics => _stats is not null;

    // ---- NIC selection (VELO-56) ----------------------------------------------------------------

    /// <summary>
    /// True when the selection checkbox is interactive: the row is a candidate NIC and the
    /// dashboard has a connected service that reports/accepts a selection and is not busy.
    /// </summary>
    public bool CanEditSelection
    {
        get => _canEditSelection;
        set
        {
            if (SetProperty(ref _canEditSelection, value))
                OnPropertyChanged(nameof(SelectionCheckBoxEnabled));
        }
    }

    /// <summary>Checkbox bound value: IsEnabled = this AND the row is a candidate NIC.</summary>
    public bool SelectionCheckBoxEnabled => _canEditSelection && IsExplicitlySelectable;

    /// <summary>
    /// The draft selection state (bound two-way). User edits raise <see cref="CheckedChangeListener"/>
    /// so the dashboard can track unapplied changes; service-driven re-syncs do not.
    /// </summary>
    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (!SetProperty(ref _isChecked, value)) return;
            if (!_suppressCheckedChanged)
                CheckedChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Raised when the user changes the draft checkbox (not on service re-sync).</summary>
    public event EventHandler? CheckedChanged;

    /// <summary>
    /// Applies (or clears) the live per-NIC statistics and refreshes the derived text.
    /// </summary>
    /// <param name="stats">This NIC's statistics, or null when there are none.</param>
    /// <param name="isServiceConnected">Decides how missing statistics are labelled.</param>
    public void UpdateStatistics(NicStatistics? stats, bool isServiceConnected)
    {
        _isServiceConnected = isServiceConnected;
        _stats = stats;
        OnPropertyChanged(nameof(SentText));
        OnPropertyChanged(nameof(ReceivedText));
        OnPropertyChanged(nameof(TcpRttText));
        OnPropertyChanged(nameof(ConnectionsEstablished));
        OnPropertyChanged(nameof(HasLiveStatistics));
    }

    /// <summary>Applies the latest measured rate; null = not measured in this interval.</summary>
    public void UpdateMeasuredRate(ThroughputRate? rate)
    {
        _measuredRate = rate;
        OnPropertyChanged(nameof(MeasuredThroughputText));
    }

    /// <summary>
    /// Merges the service-side NIC view (health state/reason, VELO-56) into the row; null
    /// clears it (e.g. the NIC disappeared from the service's inventory or the service
    /// disconnected). Never treats "no information" as unhealthy.
    /// </summary>
    /// <param name="serviceNic">The service's view of this NIC, or null when not reported.</param>
    /// <param name="isSelectedInService">True when the service's explicit selection names this NIC.</param>
    public void UpdateServiceNic(IpcNicInfo? serviceNic, bool isSelectedInService = false)
    {
        if (ReferenceEquals(_serviceNic, serviceNic) && _isSelectedInService == isSelectedInService) return;
        var previousAddress = Address;
        _serviceNic = serviceNic;
        _isSelectedInService = isSelectedInService;
        if (Address != previousAddress)
            OnPropertyChanged(nameof(Address));
        OnPropertyChanged(nameof(ExclusionReason));
        OnPropertyChanged(nameof(IsCandidate));
        OnPropertyChanged(nameof(ReportedLinkSpeedText));
        OnPropertyChanged(nameof(IsExplicitlySelectable));
        OnPropertyChanged(nameof(SelectionCheckBoxEnabled));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetailText));
    }

    /// <summary>
    /// Re-syncs the draft checkbox from the service's reported selection WITHOUT raising
    /// <see cref="CheckedChanged"/> (a re-sync is not a user edit).
    /// </summary>
    public void SetCheckedFromService(bool isChecked)
    {
        _suppressCheckedChanged = true;
        try { IsChecked = isChecked; }
        finally { _suppressCheckedChanged = false; }
    }

    private void RaiseLocalizedTextChanged()
    {
        OnPropertyChanged(nameof(ReportedLinkSpeedText));
        OnPropertyChanged(nameof(MeasuredThroughputText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(StatusDetailText));
        OnPropertyChanged(nameof(SentText));
        OnPropertyChanged(nameof(ReceivedText));
        OnPropertyChanged(nameof(TcpRttText));
        OnPropertyChanged(nameof(Address));
    }

    public void Dispose() => _loc.PropertyChanged -= _locHandler;
}
