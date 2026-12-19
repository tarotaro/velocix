using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net;

namespace MultiLAN.Service.Nics;

/// <summary>
/// Holds the service's NIC selection for <b>new</b> connections (VELO-56): either automatic
/// (every current candidate NIC) or an explicit set of candidate NIC names. The selection is
/// a policy lens over the inventory, not a second inventory: the effective binding set is
/// always recomputed from the latest <see cref="NicInventoryMonitor"/> state, so a selected
/// NIC that disconnects drops out of new-connection candidates and one that returns rejoins
/// automatically — no state is cached about the NICs themselves.
///
/// Scope rules (deliberate):
/// <list type="bullet">
///   <item>Only shapes <b>new</b> connection NIC choice. Established connections are never
///   migrated (docs/adr/0003) — a selection change takes effect through the same engine
///   rebuild path an inventory change uses.</item>
///   <item>Not persisted across service restarts: a restart returns to
///   <see cref="IpcNicSelectionMode.Auto"/>, exactly like the local proxy enablement
///   (docs/adr/0011 — no silent state carried between runs).</item>
///   <item>An explicit selection with no usable NIC leaves the engine session without an
///   engine (the proxy then reports WaitingForNics). It never silently falls back to
///   unselected NICs — that would violate the user's exclusion.</item>
/// </list>
///
/// Thread-safe: the IPC request thread and the NIC refresh loop both read/write it.
/// </summary>
public sealed class NicSelectionPolicy
{
    private readonly object _lock = new();

    private bool _explicit;
    private IReadOnlyList<string> _names = Array.Empty<string>();

    /// <summary>The current mode.</summary>
    public IpcNicSelectionMode Mode
    {
        get { lock (_lock) return _explicit ? IpcNicSelectionMode.Explicit : IpcNicSelectionMode.Auto; }
    }

    /// <summary>The explicitly selected names in selection order; empty in automatic mode.</summary>
    public IReadOnlyList<string> Names
    {
        get { lock (_lock) return _names; }
    }

    /// <summary>Returns to automatic mode (every candidate NIC usable for new connections).</summary>
    public void SetAuto()
    {
        lock (_lock)
        {
            _explicit = false;
            _names = Array.Empty<string>();
        }
    }

    /// <summary>
    /// Selects exactly <paramref name="names"/> (caller has validated and canonicalized them
    /// against the current candidate inventory). Must be non-empty — use <see cref="SetAuto"/>
    /// for automatic mode.
    /// </summary>
    public void SetExplicit(IReadOnlyList<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        if (names.Count == 0)
            throw new ArgumentException("An explicit selection needs at least one NIC; use SetAuto for automatic mode.", nameof(names));

        lock (_lock)
        {
            _explicit = true;
            _names = names.ToArray();
        }
    }

    /// <summary>
    /// The effective binding set for new connections: in automatic mode the candidates
    /// unchanged; in explicit mode the candidates whose name is selected (candidate order and
    /// link speeds preserved, so a rebuild sees the same shape it would otherwise get).
    /// </summary>
    public NicSet Apply(NicSet candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        if (!_explicit) return candidates;

        var bindings = new List<NicBinding>();
        var speeds = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (NicBinding binding in candidates.Bindings)
        {
            if (IsSelected(binding.NicName))
            {
                bindings.Add(binding);
                if (candidates.LinkSpeeds.TryGetValue(binding.NicName, out long speed))
                    speeds[binding.NicName] = speed;
            }
        }
        return new NicSet(bindings, speeds);
    }

    /// <summary>
    /// Projects the current selection against the given candidate set: which selected NICs are
    /// usable right now (<see cref="IpcNicSelection.ActiveNames"/>), which are not
    /// (<see cref="IpcNicSelection.UnavailableNames"/> — disconnected/removed/no usable IPv4;
    /// they stay selected and rejoin automatically), and a detail line when an explicit
    /// selection has nothing usable.
    /// </summary>
    public IpcNicSelection Describe(NicSet candidates)
    {
        ArgumentNullException.ThrowIfNull(candidates);

        lock (_lock)
        {
            if (!_explicit)
            {
                return new IpcNicSelection { Mode = IpcNicSelectionMode.Auto };
            }

            var active = new List<string>();
            var unavailable = new List<string>();
            foreach (string name in _names)
            {
                bool usable = false;
                foreach (NicBinding binding in candidates.Bindings)
                {
                    if (string.Equals(binding.NicName, name, StringComparison.OrdinalIgnoreCase))
                    {
                        usable = true;
                        break;
                    }
                }
                (usable ? active : unavailable).Add(name);
            }

            string detail = active.Count == 0
                ? "No selected NIC is currently usable for new connections; selected NICs rejoin automatically when they return."
                : unavailable.Count > 0
                    ? $"Selected NIC(s) not currently usable: {string.Join(", ", unavailable)}."
                    : string.Empty;

            return new IpcNicSelection
            {
                Mode = IpcNicSelectionMode.Explicit,
                Names = _names.ToArray(),
                ActiveNames = active,
                UnavailableNames = unavailable,
                Detail = detail,
            };
        }
    }

    private bool IsSelected(string nicName)
    {
        foreach (string name in _names)
        {
            if (string.Equals(name, nicName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }
}

/// <summary>
/// NIC-selection control surface used by the IPC request processor (VELO-56), mirroring
/// <c>IProxyControl</c> (VELO-31).
/// </summary>
public interface INicSelectionControl
{
    /// <summary>The current selection projected against the current inventory (thread-safe).</summary>
    IpcNicSelection GetSelection();

    /// <summary>
    /// Applies a new selection (empty <see cref="IpcNicSelectParams.NicNames"/> = automatic)
    /// and rebuilds the engine session so <b>new</b> connections use it. Established
    /// connections are not migrated. Throws <see cref="NicSelectionRejectedException"/> when a
    /// requested name is not a current candidate NIC (nothing changes in that case).
    /// </summary>
    Task<IpcNicSelection> SelectAsync(IpcNicSelectParams parameters, CancellationToken cancellationToken = default);
}

/// <summary>
/// A <c>nics.select</c> request was well-formed but referenced NICs that are not current
/// candidates (reported as <see cref="MultiLAN.Core.Ipc.IpcErrorCode.InvalidParams"/>).
/// </summary>
public sealed class NicSelectionRejectedException : Exception
{
    public NicSelectionRejectedException(string message) : base(message) { }
}
