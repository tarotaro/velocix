using System.ComponentModel;
using System.Globalization;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Services;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>One choice in the strategy selector.</summary>
public sealed record EngineStrategyOption(string Name, string Label);

/// <summary>
/// Shows the balancing strategy the service uses now and the one saved for its next start, and saves
/// another one (VELO-295). Both always come from the service. Choosing is only a draft until the user
/// presses save and confirms; nothing is ever sent again on its own.
/// </summary>
public sealed class EngineStrategyViewModel : ObservableObject, IDisposable
{
    private const string None = "—";

    private readonly IEngineStrategyConnection? _connection;
    private readonly ILocalizer _loc;
    private readonly Func<string, string, bool>? _confirm;
    private readonly PropertyChangedEventHandler _locHandler;
    private IpcEngineStrategyResult? _state;
    private bool _isServiceConnected;
    private string? _readError;
    private bool _isPending;
    private int? _processId;
    private long? _uptimeSeconds;
    private bool _lostWhileAsking;
    private bool _isBusy;
    private string? _draft; // null = no choice that differs from what the service reports
    private bool _isShowing;
    private bool _hidesSelection;
    private string _messageKey = string.Empty;
    private string _messageDetail = string.Empty;

    /// <param name="connection">Null = the strategy cannot be changed.</param>
    /// <param name="confirm">Asks the user: (title, message) → true to go ahead. Null = nothing can be changed.</param>
    public EngineStrategyViewModel(IEngineStrategyConnection? connection, ILocalizer localizer, Func<string, string, bool>? confirm = null)
    {
        _connection = connection;
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _confirm = confirm;
        SaveCommand = new RelayCommand(() => _ = SaveAsync(), () => CanSave);
        ReloadCommand = new RelayCommand(() => _ = ReloadAsync(), () => CanReload);
        _locHandler = (_, _) => Show();
        _loc.PropertyChanged += _locHandler;
    }

    /// <summary>The strategy of the running service. Saving does not change it.</summary>
    public string ActiveText => _state is { } state ? LabelOf(state.Active) : None;

    /// <summary>The strategy the service uses from its next start.</summary>
    public string NextStartText => _state is not { } state ? None
        : state.Saved is { } saved ? LabelOf(saved) : _loc.Get("Strategy.NothingSaved");

    /// <summary>Only what the connected service accepts; empty while that is unknown.</summary>
    public IReadOnlyList<EngineStrategyOption> Options { get; private set; } = Array.Empty<EngineStrategyOption>();

    /// <summary>Name of the strategy in the selector.</summary>
    public string? SelectedStrategy
    {
        get => _hidesSelection ? null : _draft ?? Reported;
        set
        {
            // While its items are replaced, a WPF selector pushes null or its old choice (see AppRuleRowViewModel).
            if (_isShowing || _state is null || value is null || value == SelectedStrategy) return;
            _draft = value == Reported ? null : value;
            SetMessage(string.Empty);
            RaiseChanged();
        }
    }

    public string SelectedDescription
        => SelectedStrategy is { } name && Options.Any(o => o.Name == name) ? GetOrEmpty("Strategy.Describe." + name) : string.Empty;

    public bool CanChoose => _connection is not null && !_isBusy && _state is { IsPersistent: true };

    public bool CanSave => CanChoose && SelectedStrategy is { } name && name != _state!.Saved && _state.Supported.Contains(name);

    public bool CanReload => _connection is not null && !_isBusy;

    /// <summary>Why nothing can be shown; empty when the service reports its strategy.</summary>
    public string UnavailableText => _state is not null ? string.Empty
        : !_isServiceConnected ? _loc.Get("Strategy.NotConnected")
        : _isPending ? _loc.Get("Strategy.Reading")
        : _readError is { } error ? Format("Strategy.ReadFailed", error)
        : _loc.Get("Strategy.Unsupported");

    /// <summary>Problems with the service's settings file; usually empty.</summary>
    public string NoticeText => _state is not { } state ? string.Empty
        : !state.IsPersistent ? _loc.Get("Strategy.NotPersistent")
        : state.Detail.Length > 0 ? Format("Strategy.LoadProblem", state.Detail)
        : string.Empty;

    /// <summary>Says that the saved strategy is not in use yet; empty when it is, or when there is none.</summary>
    public string RestartText => _state is { RestartRequired: true, Saved: { } saved } ? Format("Strategy.RestartRequired", LabelOf(saved)) : string.Empty;

    /// <summary>Shown once the service has confirmed a save.</summary>
    public string SavedMessage => _messageKey == "Strategy.Saved" ? _loc.Get(_messageKey) : string.Empty;

    /// <summary>Why the last save had no effect, or that its result is not known; empty otherwise.</summary>
    public string ProblemMessage => _messageKey.Length == 0 || _messageKey == "Strategy.Saved" ? string.Empty : Format(_messageKey, _messageDetail);

    public RelayCommand SaveCommand { get; }

    /// <summary>Reads the service's state again, e.g. after a save whose result is not known.</summary>
    public RelayCommand ReloadCommand { get; }

    private string? Reported => _state is { } state ? state.Saved ?? state.Active : null;

    /// <summary>Shows the strategy in the newest snapshot.</summary>
    public void Update(ServiceSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        IpcEngineStrategyResult? old = _state;
        _state = snapshot.EngineStrategy;
        _isServiceConnected = snapshot.Availability == ServiceAvailability.Connected;
        _readError = snapshot.EngineStrategyError;
        _isPending = snapshot.IsEngineStrategyPending;

        // A choice belongs to the state it was made from: the user must see what has replaced that state.
        // A restart replaces it too, although a service older than VELO-296 then reports the same revision again.
        int? processId = snapshot.ProcessUsage?.ProcessId;
        bool restarted = (processId is not null && _processId is not null && processId != _processId)
            || snapshot.ServiceUptimeSeconds < _uptimeSeconds;
        (_processId, _uptimeSeconds) = (processId, snapshot.ServiceUptimeSeconds);
        bool replaced = old is not null && _state is not null && (restarted || old.Revision != _state.Revision);
        if (_state is null || restarted) _lostWhileAsking = true;
        // After a restart, the new state usually follows in a later snapshot (VELO-297).
        if ((replaced || (restarted && _isPending)) && !_isBusy && _draft is not null) SetMessage("Strategy.Updated");
        else if (SavedMessage.Length > 0 && (replaced || old?.Active != _state?.Active)) SetMessage(string.Empty);
        if (_state is null || replaced) _draft = null;
        Show();
    }

    /// <summary>Saves the chosen strategy once the user has agreed. Never throws; the outcome is shown in the messages.</summary>
    public async Task SaveAsync()
    {
        if (!CanSave) return;
        // Taken before asking: snapshots keep arriving while the dialog is open, and consent covers only
        // what the user saw. If the state has changed or the service has restarted since, the service reports a conflict.
        string strategy = SelectedStrategy!;
        string revision = _state!.Revision;
        SetMessage(string.Empty);
        SetBusy(true);
        _lostWhileAsking = false;
        try
        {
            if (_confirm is null || !_confirm(_loc.Get("Strategy.ConfirmTitle"), Format("Strategy.Confirm", LabelOf(strategy))))
            {
                SetMessage(_confirm is null ? "Strategy.ConfirmUnavailable" : "Strategy.Declined");
                return;
            }
            // The choice was dropped. After a restart, a service older than VELO-296 would not refuse it (same revision).
            if (_lostWhileAsking)
            {
                SetMessage("Strategy.NotSent");
                return;
            }
            EngineStrategySaveResult result = await _connection!.SetEngineStrategyAsync(revision, strategy, userConsent: true);
            SetMessage(result.Outcome switch
            {
                EngineStrategySaveOutcome.Saved => "Strategy.Saved",
                EngineStrategySaveOutcome.Conflict => "Strategy.Conflict",
                EngineStrategySaveOutcome.Refused => "Strategy.SaveFailed",
                _ => "Strategy.SaveUnknown",
            }, result.Error ?? string.Empty);
        }
        catch (Exception ex)
        {
            SetMessage("Strategy.SaveUnknown", ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    /// <summary>Never throws. Messages about an earlier save are dropped once the current state is shown.</summary>
    public async Task ReloadAsync()
    {
        if (!CanReload) return;
        SetBusy(true);
        try
        {
            await _connection!.RefreshAsync();
            if (_state is not null) SetMessage(string.Empty);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MultiLAN] reading the balancing strategy failed: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void Show()
    {
        _isShowing = true;
        try
        {
            EngineStrategyOption[] options = _state?.Supported.Select(name => new EngineStrategyOption(name, LabelOf(name))).ToArray()
                ?? Array.Empty<EngineStrategyOption>();
            if (!options.SequenceEqual(Options)) // replacing them would close an open drop-down
            {
                Options = options;
                OnPropertyChanged(nameof(Options));
                // The selector lost its choice, but its binding has already re-read the same name. Only a value
                // that differs from the one it read makes it correct the selector (VELO-109).
                _hidesSelection = true;
                OnPropertyChanged(nameof(SelectedStrategy));
                _hidesSelection = false;
            }
            RaiseChanged();
        }
        finally
        {
            _hidesSelection = false;
            _isShowing = false;
        }
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        RaiseChanged();
    }

    private void SetMessage(string key, string detail = "")
    {
        (_messageKey, _messageDetail) = (key, detail);
        OnPropertyChanged(nameof(SavedMessage));
        OnPropertyChanged(nameof(ProblemMessage));
    }

    private void RaiseChanged()
    {
        OnPropertyChanged(nameof(SelectedStrategy));
        OnPropertyChanged(nameof(SelectedDescription));
        OnPropertyChanged(nameof(ActiveText));
        OnPropertyChanged(nameof(NextStartText));
        OnPropertyChanged(nameof(CanChoose));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanReload));
        OnPropertyChanged(nameof(UnavailableText));
        OnPropertyChanged(nameof(NoticeText));
        OnPropertyChanged(nameof(RestartText));
        OnPropertyChanged(nameof(SavedMessage));
        OnPropertyChanged(nameof(ProblemMessage));
        SaveCommand.RaiseCanExecuteChanged();
        ReloadCommand.RaiseCanExecuteChanged();
    }

    /// <summary>A strategy this GUI does not know yet is shown by its name.</summary>
    private string LabelOf(string name) => GetOrEmpty("Strategy.Name." + name) is { Length: > 0 } label ? label : name;

    private string GetOrEmpty(string key) => _loc.Get(key) is var text && text != key ? text : string.Empty;

    private string Format(string key, string value) => string.Format(CultureInfo.InvariantCulture, _loc.Get(key), value);

    public void Dispose() => _loc.PropertyChanged -= _locHandler;
}
