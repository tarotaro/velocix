using System.ComponentModel;
using MultiLAN.Core.Engine;
using MultiLAN.Presentation.Formatting;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Nics;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>
/// One NIC row on the dashboard: identity + OS-reported link speed (from the NIC inventory)
/// and, when the service is connected, the live per-NIC transfer statistics. The OS-reported
/// link speed and the measured throughput are surfaced as separate fields so the UI never
/// conflates a reported capability with a measured result.
/// </summary>
public sealed class NicRowViewModel : ObservableObject, IDisposable
{
    private readonly ILocalizer _loc;
    private readonly PropertyChangedEventHandler _locHandler;
    private NicStatistics? _stats;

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
    public string Address => string.IsNullOrEmpty(Nic.Address) ? "—" : Nic.Address;
    public bool IsCandidate => Nic.IsCandidate;

    /// <summary>OS-reported link speed, or a localized "unknown" when the OS did not report one.</summary>
    public string ReportedLinkSpeedText
        => DisplayFormat.LinkSpeedBitsPerSecondOrNull(Nic.ReportedLinkSpeedBitsPerSecond)
           ?? _loc.Get("Value.Unknown");

    /// <summary>
    /// Measured throughput. Not available yet (no live service rate sampling), so this always
    /// reads as a localized "not measured" — deliberately distinct from the reported link
    /// speed above.
    /// </summary>
    public string MeasuredThroughputText => _loc.Get("Value.NotMeasured");

    public string StatusText
    {
        get
        {
            if (Nic.IsCandidate) return _loc.Get("Nic.Candidate");
            if (Nic.IsVirtual) return _loc.Get("Nic.Virtual");
            return _loc.Get("Nic.Excluded");
        }
    }

    public string ExclusionReason => Nic.ExclusionReason;

    /// <summary>Per-NIC bytes sent from live stats, or a localized "unavailable" label.</summary>
    public string SentText => _stats is null ? _loc.Get("Stats.Unavailable") : DisplayFormat.Bytes(_stats.BytesSent);

    /// <summary>Per-NIC bytes received from live stats, or a localized "unavailable" label.</summary>
    public string ReceivedText => _stats is null ? _loc.Get("Stats.Unavailable") : DisplayFormat.Bytes(_stats.BytesReceived);

    /// <summary>Connections currently established on this NIC (0 when no live stats).</summary>
    public int ConnectionsEstablished => _stats?.ConnectionsEstablished ?? 0;

    public bool HasLiveStatistics => _stats is not null;

    /// <summary>Applies (or clears) the live per-NIC statistics and refreshes the derived text.</summary>
    public void UpdateStatistics(NicStatistics? stats)
    {
        _stats = stats;
        OnPropertyChanged(nameof(SentText));
        OnPropertyChanged(nameof(ReceivedText));
        OnPropertyChanged(nameof(ConnectionsEstablished));
        OnPropertyChanged(nameof(HasLiveStatistics));
    }

    private void RaiseLocalizedTextChanged()
    {
        OnPropertyChanged(nameof(ReportedLinkSpeedText));
        OnPropertyChanged(nameof(MeasuredThroughputText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(SentText));
        OnPropertyChanged(nameof(ReceivedText));
        OnPropertyChanged(nameof(Address));
    }

    public void Dispose() => _loc.PropertyChanged -= _locHandler;
}
