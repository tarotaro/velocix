using System.ComponentModel;
using System.Globalization;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Services;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>
/// The "browser acceleration" onboarding (VELO-56): the user-facing front end to VELO-54's
/// system-proxy state machine. It lets a user, with one explicit consent, point normally-launched
/// Chrome / Edge at the VELOCIX loopback proxy and stop/restore their original configuration at
/// any time.
///
/// It owns no proxy logic — consent gating, backup-before-change, conflict safety, exact restore
/// and drift detection all live in Core's <see cref="SystemProxyManager"/> behind
/// <see cref="ISystemProxyControl"/>. This view model only turns the returned outcomes into
/// localized, honest UI state: it never claims the feature changed a Windows setting it could not,
/// surfaces drift and restore-retry explicitly, and always shows the out-of-scope boundary
/// (QUIC/HTTP3, UDP, non-proxy apps, TLS) so the user is not misled about what acceleration covers.
///
/// VELO-56 (review M1): enabling additionally requires the VELOCIX local proxy to be listening
/// (<see cref="IsLocalProxyRunning"/>). Pointing Chrome/Edge at a loopback proxy that is not
/// running would break their connectivity, so the enable action is gated — and if the proxy
/// stops while acceleration is managed, the UI warns explicitly instead of silently leaving
/// the browser pointed at a dead endpoint. Stopping/restoring is never gated (it can only
/// re-establish connectivity).
/// </summary>
public sealed class BrowserAccelerationViewModel : ObservableObject, IDisposable
{
    private readonly ISystemProxyControl _control;
    private readonly ILocalizer _loc;
    private readonly Func<string> _proxyEndpointProvider;
    private readonly Func<string, string, bool>? _confirm;
    private readonly Func<bool>? _isLocalProxyRunning;
    private readonly Action<Action> _dispatch;
    private readonly ProxyControlGate? _gate;
    private readonly PropertyChangedEventHandler _locHandler;

    private SystemProxyStatus _status;
    private bool _isBusy;
    private string _message = string.Empty;
    private bool _needsRestoreRetry;

    /// <param name="proxyEndpointProvider">
    /// Yields the loopback endpoint the WinINET proxy should point at (e.g. <c>"127.0.0.1:18080"</c>).
    /// </param>
    /// <param name="confirm">
    /// Asks the user to consent to enabling acceleration: (title, message) → true when agreed.
    /// Null = no way to ask, so enabling is refused (consent is never assumed).
    /// </param>
    /// <param name="isLocalProxyRunning">
    /// VELO-56 gate (review M1): true when the VELOCIX local proxy is listening, so the endpoint
    /// the Windows proxy would point at actually accepts connections. Null = no gate wired (the
    /// legacy behaviour: enabling depends on consent alone). While the gate is closed, enabling is
    /// refused and <see cref="GateBlockedText"/> explains why; while acceleration is managed and
    /// the gate closes, <see cref="GateWarningText"/> warns that browsers will fail to connect.
    /// </param>
    /// <param name="dispatch">Marshals status refreshes onto the UI thread; defaults to inline (for tests).</param>
    public BrowserAccelerationViewModel(
        ISystemProxyControl control,
        ILocalizer localizer,
        Func<string> proxyEndpointProvider,
        Func<string, string, bool>? confirm = null,
        Func<bool>? isLocalProxyRunning = null,
        Action<Action>? dispatch = null,
        ProxyControlGate? gate = null)
    {
        _control = control ?? throw new ArgumentNullException(nameof(control));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _proxyEndpointProvider = proxyEndpointProvider ?? throw new ArgumentNullException(nameof(proxyEndpointProvider));
        _confirm = confirm;
        _isLocalProxyRunning = isLocalProxyRunning;
        _dispatch = dispatch ?? (action => action());
        _gate = gate;

        EnableCommand = new RelayCommand(() => _ = EnableAsync(), () => CanEnable);
        DisableCommand = new RelayCommand(() => _ = DisableAsync(), () => CanDisable);
        RefreshStatusCommand = new RelayCommand(RefreshStatus);

        _status = SafeGetStatus();
        _locHandler = (_, _) => RaiseLocalizedTextChanged();
        _loc.PropertyChanged += _locHandler;
    }

    public ILocalizer Localizer => _loc;

    public RelayCommand EnableCommand { get; }
    public RelayCommand DisableCommand { get; }
    public RelayCommand RefreshStatusCommand { get; }

    // ---- state ------------------------------------------------------------------------------

    /// <summary>Feature available (Windows, user context); false elsewhere.</summary>
    public bool IsSupported => _status.Available;

    /// <summary>VELOCIX currently owns the WinINET proxy (a backup exists).</summary>
    public bool IsManaged => _status.ManagedByVelocix;

    /// <summary>Managing, but something else changed the live proxy away from what VELOCIX applied.</summary>
    public bool IsDrifted => _status.Drifted;

    /// <summary>The restore write did not verifiably take; the user should retry Stop.</summary>
    public bool NeedsRestoreRetry
    {
        get => _needsRestoreRetry;
        private set => SetProperty(ref _needsRestoreRetry, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                RaiseCommandsChanged();
        }
    }

    /// <summary>
    /// VELO-56 gate (review M1): true when the VELOCIX local proxy is listening (or no gate is
    /// wired). Enabling while this is false would point the browsers at a dead endpoint.
    /// </summary>
    public bool IsLocalProxyRunning => _isLocalProxyRunning?.Invoke() ?? true;

    /// <summary>
    /// Can enable: supported, not busy, not already managing, and the local proxy is listening
    /// (VELO-56 M1 gate — never point the browsers at a proxy that is not running).
    /// </summary>
    public bool CanEnable => IsSupported && !_isBusy && !_status.ManagedByVelocix && IsLocalProxyRunning;

    /// <summary>
    /// Can stop/restore: supported, not busy, and currently managing. Deliberately NOT gated on
    /// the local proxy — restoring can only re-establish the user's original connectivity.
    /// </summary>
    public bool CanDisable => IsSupported && !_isBusy && _status.ManagedByVelocix;

    /// <summary>
    /// Why enabling is currently blocked by the proxy gate (localized), or empty when the gate
    /// is open / the feature is unsupported / acceleration is already managed.
    /// </summary>
    public string GateBlockedText => IsSupported && !IsManaged && !IsLocalProxyRunning
        ? _loc.Get("BrowserAccel.GateBlocked")
        : string.Empty;

    /// <summary>
    /// VELO-56 warning shown while acceleration is managed but the local proxy is not listening:
    /// browsers pointed at the loopback proxy will fail to connect until it runs again.
    /// </summary>
    public string GateWarningText => IsSupported && IsManaged && !IsLocalProxyRunning
        ? _loc.Get("BrowserAccel.GateWarning")
        : string.Empty;

    public string Title => _loc.Get("BrowserAccel.Title");
    public string Description => _loc.Get("BrowserAccel.Description");
    public string EnableText => _loc.Get("BrowserAccel.Enable");
    public string DisableText => _loc.Get("BrowserAccel.Disable");

    /// <summary>The high-level state line (unavailable / drifted / on / off).</summary>
    public string StateText => _loc.Get(
        !IsSupported ? "BrowserAccel.State.Unavailable"
        : IsDrifted ? "BrowserAccel.State.Drifted"
        : IsManaged ? "BrowserAccel.State.On"
        : "BrowserAccel.State.Off");

    /// <summary>The applied endpoint while managing, otherwise empty.</summary>
    public string AppliedServerText => IsManaged && _status.AppliedProxyServer.Length > 0
        ? string.Format(CultureInfo.InvariantCulture, _loc.Get("BrowserAccel.AppliedServer"), _status.AppliedProxyServer)
        : string.Empty;

    /// <summary>When the original configuration was captured, while managing; otherwise empty.</summary>
    public string CapturedAtText => IsManaged && _status.BackupCapturedAt is { } at
        ? string.Format(CultureInfo.InvariantCulture, _loc.Get("BrowserAccel.CapturedAt"),
            at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
        : string.Empty;

    /// <summary>Diagnostics: the live WinINET configuration VELOCIX observed (credential-free), or empty.</summary>
    public string DiagnosticsText => _status.Current is { } c
        ? string.Format(CultureInfo.InvariantCulture, _loc.Get("BrowserAccel.Diagnostics"), c.Describe())
        : string.Empty;

    /// <summary>The out-of-scope boundary, always shown so the user is not misled about coverage.</summary>
    public string OutOfScopeText => _loc.Get("BrowserAccel.OutOfScope");

    /// <summary>Result of the last action (localized), or empty.</summary>
    public string Message
    {
        get => _message;
        private set => SetProperty(ref _message, value);
    }

    // ---- behaviour --------------------------------------------------------------------------

    /// <summary>Re-reads the live status (for a poll timer or after an external change). Never throws.</summary>
    public void RefreshStatus()
    {
        _status = SafeGetStatus();
        RaiseStatusChanged();
    }

    /// <summary>
    /// VELO-56: the dashboard calls this on every service snapshot — the local-proxy gate
    /// (<see cref="IsLocalProxyRunning"/>) may have changed without the system-proxy status
    /// changing, so re-evaluate the gate-dependent state and command availability. Never throws.
    /// </summary>
    public void NotifyServiceStateChanged() => RaiseStatusChanged();

    /// <summary>
    /// Enables acceleration: asks for consent (explaining scope), then applies. The apply runs
    /// on the shared proxy-control gate when one is wired (VELO-291 review P2, round 2), so it
    /// can never overtake or land after a tray stop; a stop announced while the apply waits on
    /// the gate makes the apply skip instead of re-pointing the browsers at a stopped listener.
    /// VELO-291 review P2 (round 3) closes the two orders the stop mark alone cannot see — a
    /// stop announced BEFORE the click captured its mark (its IPC response still in flight) and
    /// a stop that completed during the consent dialog: right before the apply writes, the LIVE
    /// running state is re-checked, and the apply skips when the local proxy is no longer
    /// listening. Declining, or having no way to ask, changes nothing. Never throws.
    /// </summary>
    public async Task EnableAsync()
    {
        if (!IsSupported || _isBusy || _status.ManagedByVelocix) return;

        // VELO-56 review M1: re-check the proxy gate at execution time and say why — the local
        // proxy may have stopped between the button becoming enabled and the click being
        // processed, and enabling against a dead endpoint would break browser connectivity.
        if (!IsLocalProxyRunning)
        {
            Message = _loc.Get("BrowserAccel.GateBlocked");
            return;
        }

        string endpoint = _proxyEndpointProvider();
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            Message = _loc.Get("BrowserAccel.NoEndpoint");
            return;
        }

        if (_confirm is null)
        {
            Message = _loc.Get("BrowserAccel.ConfirmUnavailable");
            return;
        }

        string confirmMessage = string.Format(CultureInfo.InvariantCulture,
            _loc.Get("BrowserAccel.ConfirmMessage"), endpoint);
        if (!_confirm(_loc.Get("BrowserAccel.ConfirmTitle"), confirmMessage))
        {
            Message = _loc.Get("BrowserAccel.Declined");
            return;
        }

        IsBusy = true;
        try
        {
            // VELO-291 review P2 (round 2): the apply must be ordered against the tray stop on the
            // shared proxy-control gate, and must never re-point WinINET at a listener a stop has
            // already taken down. Capture the gate's stop mark BEFORE queuing; if a stop is
            // announced while the apply waits (the mark advanced), the apply skips itself — the
            // user already stopped acceleration, and enabling now would leave the browsers pointed
            // at a dead endpoint.
            //
            // VELO-291 review P2 (round 3): the mark alone cannot see every stop. A stop announced
            // BEFORE this click captured its mark (its stop IPC response still in flight, the gate
            // held by the coordinator) leaves the mark unchanged at capture time, and a stop that
            // completed during the consent dialog leaves no trace on the mark either — in both
            // orders the apply reaches the gate believing no stop is pending. So the LIVE running
            // state is re-checked right before the write (ApplyIfStillListeningAsync below): when
            // the local proxy is no longer listening, the apply skips instead of pointing the
            // browsers at a dead endpoint.
            long stopMark = _gate?.StopGeneration ?? 0;
            if (_gate is null)
            {
                await ApplyIfStillListeningAsync();
            }
            else
            {
                await _gate.RunAsync(async () =>
                {
                    if (_gate.StopGeneration != stopMark)
                    {
                        Message = _loc.Get("BrowserAccel.GateBlocked");
                        return;
                    }

                    await ApplyIfStillListeningAsync();
                });
            }
        }
        finally
        {
            IsBusy = false;
        }

        async Task ApplyIfStillListeningAsync()
        {
            // VELO-291 review P2 (round 3): the last line of defence before the WinINET write —
            // whatever happened between the entry check, the consent dialog and the gate wait, a
            // stop that took the local proxy down must never be followed by a write pointing the
            // browsers at it.
            if (!IsLocalProxyRunning)
            {
                Message = _loc.Get("BrowserAccel.GateBlocked");
                return;
            }

            await ApplyAsync();
        }

        async Task ApplyAsync()
        {
            SystemProxyApplyResult result = await Task.Run(() => _control.Enable(endpoint.Trim(), userConsent: true));
            NeedsRestoreRetry = false;
            Message = DescribeApply(result);
            RefreshStatus();
        }
    }

    /// <summary>Stops acceleration and restores the original configuration, surfacing a retry on failure. Never throws.</summary>
    public async Task DisableAsync()
    {
        if (!CanDisable) return;

        IsBusy = true;
        try
        {
            SystemProxyRestoreResult result = await Task.Run(() => _control.Disable());
            NeedsRestoreRetry = result.NeedsRetry;
            Message = DescribeRestore(result);
            RefreshStatus();
        }
        finally
        {
            IsBusy = false;
        }
    }

    // Caller owns ProxyControlGate. Do not queue another operation on the same gate.
    internal string ApplyAfterStart(int port)
    {
        RefreshStatus();
        if (!IsLocalProxyRunning || IsBusy || IsDrifted)
            return Message = _loc.Get("BrowserAccel.GateBlocked");
        var result = _control.EnableAfterStartConsent($"127.0.0.1:{port}");
        NeedsRestoreRetry = result.NeedsRetry;
        Message = DescribeApply(result);
        RefreshStatus();
        return result.Succeeded ? string.Empty : Message;
    }

    public string RestoreOnStop()
    {
        var result = _control.Disable();
        NeedsRestoreRetry = result.NeedsRetry;
        Message = DescribeRestore(result);
        RefreshStatus();
        return result.Succeeded ? string.Empty : Message;
    }

    private SystemProxyStatus SafeGetStatus()
    {
        try { return _control.GetStatus(); }
        catch
        {
            // The seam contract is non-throwing, but a misbehaving implementation must not crash
            // the GUI: degrade to "unavailable" rather than propagate.
            return new SystemProxyStatus(false, false, string.Empty, false, null, null);
        }
    }

    private string DescribeApply(SystemProxyApplyResult r) => r.Outcome switch
    {
        SystemProxyApplyOutcome.Applied => _loc.Get("BrowserAccel.Result.Applied"),
        SystemProxyApplyOutcome.AlreadyApplied => _loc.Get("BrowserAccel.Result.AlreadyApplied"),
        SystemProxyApplyOutcome.ConsentRequired => _loc.Get("BrowserAccel.Result.ConsentRequired"),
        SystemProxyApplyOutcome.Unavailable => _loc.Get("BrowserAccel.Result.Unavailable"),
        SystemProxyApplyOutcome.VerifyFailed => _loc.Get("BrowserAccel.Result.VerifyFailed"),
        SystemProxyApplyOutcome.Conflict => string.Format(CultureInfo.InvariantCulture,
            _loc.Get("BrowserAccel.Result.Conflict"), ConflictText(r.Conflict),
            r.Current?.Describe() ?? string.Empty),
        _ => _loc.Get("BrowserAccel.Result.Failed"),
    };

    private string DescribeRestore(SystemProxyRestoreResult r) => r.Outcome switch
    {
        SystemProxyRestoreOutcome.Restored => _loc.Get("BrowserAccel.Result.Restored"),
        SystemProxyRestoreOutcome.NothingToRestore => _loc.Get("BrowserAccel.Result.NothingToRestore"),
        SystemProxyRestoreOutcome.VerifyFailed => _loc.Get("BrowserAccel.Result.RestoreVerifyFailed"),
        SystemProxyRestoreOutcome.Unavailable => _loc.Get("BrowserAccel.Result.Unavailable"),
        _ => _loc.Get("BrowserAccel.Result.RestoreFailed"),
    };

    private string ConflictText(SystemProxyConflictKind kind) => _loc.Get(kind switch
    {
        SystemProxyConflictKind.ExistingProxy => "BrowserAccel.Conflict.ExistingProxy",
        SystemProxyConflictKind.AutoConfigScript => "BrowserAccel.Conflict.AutoConfigScript",
        SystemProxyConflictKind.AutoDetect => "BrowserAccel.Conflict.AutoDetect",
        SystemProxyConflictKind.OrganizationPolicy => "BrowserAccel.Conflict.OrganizationPolicy",
        _ => "BrowserAccel.Conflict.Generic",
    });

    private void RaiseStatusChanged() => _dispatch(() =>
    {
        OnPropertyChanged(nameof(IsSupported));
        OnPropertyChanged(nameof(IsManaged));
        OnPropertyChanged(nameof(IsDrifted));
        OnPropertyChanged(nameof(IsLocalProxyRunning));
        OnPropertyChanged(nameof(CanEnable));
        OnPropertyChanged(nameof(CanDisable));
        OnPropertyChanged(nameof(GateBlockedText));
        OnPropertyChanged(nameof(GateWarningText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(AppliedServerText));
        OnPropertyChanged(nameof(CapturedAtText));
        OnPropertyChanged(nameof(DiagnosticsText));
        RaiseCommandsChanged();
    });

    private void RaiseCommandsChanged()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(CanEnable));
        OnPropertyChanged(nameof(CanDisable));
        EnableCommand.RaiseCanExecuteChanged();
        DisableCommand.RaiseCanExecuteChanged();
    }

    private void RaiseLocalizedTextChanged()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(EnableText));
        OnPropertyChanged(nameof(DisableText));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(AppliedServerText));
        OnPropertyChanged(nameof(CapturedAtText));
        OnPropertyChanged(nameof(DiagnosticsText));
        OnPropertyChanged(nameof(OutOfScopeText));
        OnPropertyChanged(nameof(GateBlockedText));
        OnPropertyChanged(nameof(GateWarningText));
    }

    public void Dispose() => _loc.PropertyChanged -= _locHandler;
}
