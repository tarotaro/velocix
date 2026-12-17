using System.Net.NetworkInformation;
using MultiLAN.Core.Health;
using MultiLAN.Core.Models;
using MultiLAN.Core.Net;

namespace MultiLAN.Service.Nics;

/// <summary>
/// Bridges the service's periodic NIC inventory (<see cref="NicInventoryMonitor"/> refresh
/// results) into Core's <see cref="NicHealthTracker"/> (VELO-15, docs/adr/0008): every
/// refresh is mapped to identity/link observations and applied to the tracker, which owns
/// the state machine (diffs, link changes, cooldowns, rejoin). The host then hands the
/// same tracker to every engine session it (re)builds, so health state survives engine
/// rebuilds and only shapes <b>new</b> connection selection — established connections are
/// never migrated.
///
/// The monitor is a pure mapper + owner: detection failure upstream simply means no
/// observations are applied (the previous health state is kept — nothing is fabricated),
/// and no Windows event subscriptions are required (the existing periodic refresh drives
/// everything). Observations and records carry identity/link facts and counters only —
/// never credentials, TLS plaintext or payload content.
/// </summary>
public sealed class NicHealthMonitor
{
    private readonly NicHealthTracker _tracker;

    public NicHealthMonitor(NicHealthOptions? options = null, TimeProvider? timeProvider = null)
    {
        _tracker = new NicHealthTracker(options, timeProvider);
    }

    /// <summary>
    /// The underlying tracker. The host passes this to <see cref="Engine.EngineSession"/>
    /// so engines select from healthy NICs and feed their connect outcomes back.
    /// </summary>
    public NicHealthTracker Tracker => _tracker;

    /// <summary>
    /// Applies one inventory refresh. All classified adapters are mapped (the tracker
    /// ignores never-candidate adapters such as virtual/VPN ones); link state comes from
    /// the OS operational status and the binding identity from the same first-usable-IPv4
    /// rule the engine bindings use, so an address/ifIndex change is detected exactly
    /// when the engine's binding for the NIC would change.
    /// </summary>
    public void Observe(NicInventoryMonitor.RefreshResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _tracker.ObserveInventory(result.All.Select(Map).ToList());
    }

    /// <summary>Diagnostic snapshot of every tracked NIC (stable order); safe for IPC/logs.</summary>
    public IReadOnlyList<NicHealthRecord> Snapshot() => _tracker.Snapshot();

    /// <summary>True when the tracker has a record for <paramref name="nicName"/>; fills in the record.</summary>
    public bool TryGetHealth(string nicName, out NicHealthRecord record)
    {
        ArgumentNullException.ThrowIfNull(nicName);
        // Snapshot() is atomic and materializes elapsed cooldowns; the scan is O(NICs).
        foreach (NicHealthRecord candidate in _tracker.Snapshot())
        {
            if (string.Equals(candidate.NicName, nicName, StringComparison.Ordinal))
            {
                record = candidate;
                return true;
            }
        }
        record = null!;
        return false;
    }

    private static NicHealthObservation Map(AdapterInfo info)
    {
        NicBinding? binding = NicBinding.FromAdapterIPv4(info);
        return new NicHealthObservation
        {
            NicName = info.Name,
            IsCandidate = info.IsCandidate,
            IsLinkUp = info.Descriptor.OperationalStatus == OperationalStatus.Up,
            LinkSpeedBitsPerSecond = info.Descriptor.SpeedBitsPerSecond,
            LocalAddress = binding?.LocalAddress.ToString() ?? string.Empty,
            InterfaceIndex = binding?.InterfaceIndex ?? info.Descriptor.IPv4InterfaceIndex,
            ExclusionReason = info.ExclusionReason,
        };
    }
}
