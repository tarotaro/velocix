using System.Net.NetworkInformation;

namespace MultiLAN.Core.Detection;

/// <summary>
/// Production <see cref="INicChangeSignal"/> backed by <see cref="NetworkChange.NetworkAddressChanged"/>
/// (VELO-60, docs/adr/0015): the OS-level, user-mode change notification .NET exposes without
/// admin rights, drivers or Windows setting changes. It fires when the set of reachable
/// network addresses/interfaces changes — adapter plug/unplug, address (re)assignment and
/// the link transitions that accompany them.
///
/// Honest boundary: this is a *trigger*, not a state feed, and OS event sources are not
/// guaranteed lossless — a pure carrier change without an address change, or a change the
/// OS coalesces away, may not raise an event. Consumers must therefore keep their periodic
/// re-detection as the fallback (the service host does); a missed notification delays
/// detection by one refresh interval, it never corrupts state.
///
/// The OS subscription is wired in the constructor and released by <see cref="Dispose"/>
/// (idempotent). The class compiles and runs on every OS; on non-Windows platforms the
/// underlying event simply fires rarely, which is harmless. Tests inject synthetic
/// add/remove handlers instead of waiting for real OS events.
/// </summary>
public sealed class SystemNicChangeSignal : INicChangeSignal, IDisposable
{
    private readonly Action<NetworkAddressChangedEventHandler> _addHandler;
    private readonly Action<NetworkAddressChangedEventHandler> _removeHandler;
    private readonly object _lock = new();
    private NetworkAddressChangedEventHandler? _osHandler;
    private bool _disposed;

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <summary>Wires the OS notification (subscribed for the object's whole lifetime).</summary>
    public SystemNicChangeSignal()
        : this(null, null)
    {
    }

    /// <param name="addHandler">
    /// Subscription mechanism seam; null = <c>NetworkChange.NetworkAddressChanged +=</c>.
    /// Tests inject a synthetic registrar so they can raise notifications deterministically.
    /// </param>
    /// <param name="removeHandler">
    /// Unsubscription mechanism seam; null = <c>NetworkChange.NetworkAddressChanged -=</c>.
    /// </param>
    public SystemNicChangeSignal(
        Action<NetworkAddressChangedEventHandler>? addHandler,
        Action<NetworkAddressChangedEventHandler>? removeHandler)
    {
        _addHandler = addHandler ?? ((Action<NetworkAddressChangedEventHandler>)(h => NetworkChange.NetworkAddressChanged += h));
        _removeHandler = removeHandler ?? ((Action<NetworkAddressChangedEventHandler>)(h => NetworkChange.NetworkAddressChanged -= h));

        _osHandler = OnOsChanged;
        _addHandler(_osHandler);
    }

    /// <summary>Number of times the OS source raised a notification (diagnostics/tests).</summary>
    public int OsNotificationCount { get; private set; }

    private void OnOsChanged(object? sender, EventArgs e)
    {
        OsNotificationCount++;
        try
        {
            // A faulty consumer must not crash the OS event path or the service: the
            // periodic re-detection fallback keeps working regardless.
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception)
        {
            // Swallowed by design (notification-only seam; consumers log their own failures).
        }
    }

    /// <summary>Releases the OS subscription; idempotent and safe from any thread.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            if (_osHandler is { } handler)
            {
                _osHandler = null;
                try { _removeHandler(handler); }
                catch (Exception) { /* best-effort unsubscribe; the process is tearing down */ }
            }
            Changed = null; // drop consumer references (allowed inside the declaring class)
        }
    }
}
