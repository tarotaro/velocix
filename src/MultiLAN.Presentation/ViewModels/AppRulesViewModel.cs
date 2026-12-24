using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using MultiLAN.Core.AppRouting;
using MultiLAN.Core.Ipc;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Services;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>One choice in a rule's route selector.</summary>
public sealed record AppRouteOption(AppRouteMode Mode, string? NicName, string Label);

/// <summary>One application's rule as the service reports it. Choosing another route sends the change.</summary>
public sealed class AppRuleRowViewModel : ObservableObject
{
    private readonly AppRulesViewModel _owner;
    private bool _isShowing;
    private bool _hidesSelection;

    internal AppRuleRowViewModel(AppRulesViewModel owner, AppRouteRule rule)
    {
        _owner = owner;
        Rule = rule;
        Options = owner.OptionsFor(rule);
        RemoveCommand = new RelayCommand(() => _ = _owner.RemoveAsync(this));
    }

    public AppRouteRule Rule { get; private set; }

    public string ExecutablePath => Rule.ExecutablePath;
    public string FileName => ExecutablePath[(ExecutablePath.LastIndexOf('\\') + 1)..];

    /// <summary>Automatic, excluded, one per usable NIC — and the rule's own NIC while it is unavailable.</summary>
    public IReadOnlyList<AppRouteOption> Options { get; private set; }

    public AppRouteOption? SelectedOption
    {
        get => _hidesSelection ? null : Options.FirstOrDefault(o => o.Mode == Rule.Mode && string.Equals(o.NicName, Rule.NicName, StringComparison.OrdinalIgnoreCase));
        set
        {
            // While their items are replaced, WPF selectors push null, or their old choice if the new
            // items contain an equal one. Neither is the user's: asking again would never end (VELO-109).
            if (_isShowing || value is null || value == SelectedOption) return;
            _owner.RequestChange(this, value);
        }
    }

    /// <summary>What the rule would amount to with the NICs that exist now.</summary>
    public string OutcomeText => _owner.DescribeOutcome(Rule);

    public RelayCommand RemoveCommand { get; }

    /// <summary>Shows <paramref name="rule"/>, discarding a choice that was not accepted.</summary>
    internal void Show(AppRouteRule rule)
    {
        _isShowing = true;
        try
        {
            Rule = rule;
            IReadOnlyList<AppRouteOption> options = _owner.OptionsFor(rule);
            if (!options.SequenceEqual(Options)) // otherwise the selector need not rebuild its items
            {
                Options = options;
                OnPropertyChanged(nameof(Options));
            }
            // After a choice, a WPF binding has already re-read the stored option while the selector still
            // shows the choice. Only a value that differs from the one it read makes it correct the selector.
            _hidesSelection = true;
            OnPropertyChanged(nameof(SelectedOption));
            _hidesSelection = false;
            OnPropertyChanged(nameof(SelectedOption));
            OnPropertyChanged(nameof(OutcomeText));
        }
        finally
        {
            _hidesSelection = false;
            _isShowing = false;
        }
    }
}

/// <summary>
/// Editor of the per-application routing rules. The service owns them: every edit is sent to it
/// once the user has confirmed it, and the rows always show what it reports back. It stores the rules but does not route by them
/// yet (that needs the WFP phase, docs/adr/0012), which the view states.
/// </summary>
public sealed class AppRulesViewModel : ObservableObject, IDisposable
{
    private readonly IAppRulesConnection? _connection;
    private readonly ILocalizer _loc;
    private readonly Func<string?>? _pickExecutable;
    private readonly Func<string, string, bool>? _confirm;
    private readonly Action<Action> _defer;
    private readonly PropertyChangedEventHandler _locHandler;
    private IpcAppRulesResult? _state;
    private bool _isServiceConnected;
    private bool _isBusy;
    private IReadOnlyList<string> _usableNics = Array.Empty<string>();
    private string _newPath = string.Empty;
    private string _messageKey = string.Empty;
    private string _messageDetail = string.Empty;

    /// <param name="connection">Null = the rules cannot be edited.</param>
    /// <param name="pickExecutable">Shows a file dialog; null result = cancelled.</param>
    /// <param name="confirm">Asks the user: (title, message) → true to go ahead. Null = nothing can be changed.</param>
    /// <param name="defer">
    /// Runs an action once the current UI event is over, so that no dialog opens while a selector
    /// is still updating its binding. Null = immediately.
    /// </param>
    public AppRulesViewModel(IAppRulesConnection? connection, ILocalizer localizer, Func<string?>? pickExecutable = null,
        Func<string, string, bool>? confirm = null, Action<Action>? defer = null)
    {
        _connection = connection;
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _pickExecutable = pickExecutable;
        _confirm = confirm;
        _defer = defer ?? (action => action());
        AddCommand = new RelayCommand(() => _ = AddAsync(), () => CanEdit);
        BrowseCommand = new RelayCommand(Browse, () => CanEdit && _pickExecutable is not null);

        _locHandler = (_, _) =>
        {
            OnPropertyChanged(string.Empty);
            RefreshRows();
        };
        _loc.PropertyChanged += _locHandler;
    }

    public ObservableCollection<AppRuleRowViewModel> Rows { get; } = new();

    public bool CanEdit => _state is not null && _connection is not null && !_isBusy;
    public bool ShowsEmptyText => _state is not null && Rows.Count == 0;

    /// <summary>Why no rules are shown; empty when the service reports them.</summary>
    public string UnavailableText => _state is not null ? string.Empty
        : _loc.Get(_isServiceConnected ? "AppRules.Unsupported" : "AppRules.NotConnected");

    /// <summary>What the user should know about how the service stores the rules; usually empty.</summary>
    public string NoticeText => _state is not { } state ? string.Empty
        : state.Detail.Length > 0 ? Label("AppRules.LoadProblem", state.Detail)
        : state.IsPersistent ? string.Empty
        : _loc.Get("AppRules.NotPersistent");

    public string NewPath { get => _newPath; set => SetProperty(ref _newPath, value ?? string.Empty); }

    /// <summary>Why the last edit had no effect; empty otherwise.</summary>
    public string Message => _messageKey.Length == 0 ? string.Empty : Label(_messageKey, _messageDetail);

    /// <summary>Adds <see cref="NewPath"/> with the automatic route.</summary>
    public RelayCommand AddCommand { get; }
    public RelayCommand BrowseCommand { get; }

    /// <summary>Shows the rules in the newest snapshot.</summary>
    /// <param name="usableNics">NICs a rule may name. Virtual/VPN adapters must not be passed.</param>
    public void Update(ServiceSnapshot snapshot, IReadOnlyList<string> usableNics)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        bool nicsChanged = !_usableNics.SequenceEqual(usableNics, StringComparer.Ordinal);
        bool connected = snapshot.Availability == ServiceAvailability.Connected;
        bool stateChanged = !ReferenceEquals(_state, snapshot.AppRules) || connected != _isServiceConnected;
        if (!nicsChanged && !stateChanged) return; // replacing the options would close an open drop-down

        _usableNics = usableNics.ToArray();
        _isServiceConnected = connected;
        _state = snapshot.AppRules;
        ShowRules(_state?.Rules ?? Array.Empty<AppRouteRule>(), nicsChanged);
        if (stateChanged) RaiseStateChanged();
    }

    private void ShowRules(IReadOnlyList<AppRouteRule> rules, bool force)
    {
        if (rules.Select(r => r.ExecutablePath).SequenceEqual(Rows.Select(r => r.ExecutablePath), StringComparer.Ordinal))
        {
            for (int i = 0; i < rules.Count; i++)
                if (force || Rows[i].Rule != rules[i]) Rows[i].Show(rules[i]);
            return;
        }
        Rows.Clear();
        foreach (AppRouteRule rule in rules) Rows.Add(new AppRuleRowViewModel(this, rule));
    }

    internal IReadOnlyList<AppRouteOption> OptionsFor(AppRouteRule rule)
    {
        var options = new List<AppRouteOption>
        {
            new(AppRouteMode.Auto, null, _loc.Get("AppRules.Mode.Auto")),
            new(AppRouteMode.Excluded, null, _loc.Get("AppRules.Mode.Excluded")),
        };
        options.AddRange(_usableNics.Select(n => new AppRouteOption(AppRouteMode.SpecificNic, n, Label("AppRules.Mode.Nic", n))));
        if (AppRouteResolver.Resolve(rule, _usableNics) == AppRouteOutcome.WindowsRoutingNicUnavailable)
            options.Add(new AppRouteOption(AppRouteMode.SpecificNic, rule.NicName, Label("AppRules.Mode.NicUnavailable", rule.NicName!)));
        return options;
    }

    internal string DescribeOutcome(AppRouteRule rule) => AppRouteResolver.Resolve(rule, _usableNics) switch
    {
        AppRouteOutcome.Distributed => _loc.Get("AppRules.Outcome.Distributed"),
        AppRouteOutcome.Pinned => Label("AppRules.Outcome.Pinned", rule.NicName!),
        AppRouteOutcome.WindowsRoutingNicUnavailable => Label("AppRules.Outcome.NicUnavailable", rule.NicName!),
        _ => _loc.Get("AppRules.Outcome.WindowsRouting"),
    };

    internal Task<bool> RemoveAsync(AppRuleRowViewModel row)
        => SendAsync(Rows.Where(r => r != row).Select(r => r.Rule), Label("AppRules.ConfirmRemove", row.ExecutablePath));

    internal void RequestChange(AppRuleRowViewModel row, AppRouteOption option) => _defer(() =>
    {
        if (!Rows.Contains(row)) return; // removed in the meantime
        var rule = new AppRouteRule(row.ExecutablePath, option.Mode, option.NicName);
        _ = SendAsync(Rows.Select(r => r == row ? rule : r.Rule),
            string.Format(CultureInfo.InvariantCulture, _loc.Get("AppRules.ConfirmChange"), row.ExecutablePath, option.Label));
    });

    /// <summary>Adds <see cref="NewPath"/>. Never throws; a failure is shown in <see cref="Message"/>.</summary>
    public async Task AddAsync()
    {
        if (!CanEdit) return;
        string? path = AppRouteRule.NormalizePath(NewPath);
        string problem = path is null ? "AppRules.InvalidPath"
            : Rows.Any(r => string.Equals(r.ExecutablePath, path, StringComparison.OrdinalIgnoreCase)) ? "AppRules.Duplicate"
            : Rows.Count >= AppRouteRule.MaxRules ? "AppRules.TooMany"
            : string.Empty;
        SetMessage(problem);
        if (problem.Length == 0 && await SendAsync(Rows.Select(r => r.Rule).Append(new AppRouteRule(path!, AppRouteMode.Auto)),
                Label("AppRules.ConfirmAdd", path!)))
            NewPath = string.Empty;
    }

    private void Browse()
    {
        if (_pickExecutable?.Invoke() is not { } path) return;
        NewPath = path;
        _ = AddAsync();
    }

    /// <summary>Sends <paramref name="rules"/> only after the user has agreed to <paramref name="question"/>.</summary>
    private async Task<bool> SendAsync(IEnumerable<AppRouteRule> rules, string question)
    {
        if (!CanEdit) return false;
        // Taken before asking: snapshots keep arriving while the dialog is open, and consent covers
        // only what the user saw. If the rules have changed since, the service reports a conflict.
        AppRouteRule[] edited = rules.ToArray();
        string revision = _state!.Revision;
        SetMessage(string.Empty);
        SetBusy(true);
        bool success = false;
        try
        {
            if (_confirm is null || !_confirm(_loc.Get("AppRules.ConfirmTitle"), question))
            {
                SetMessage(_confirm is null ? "AppRules.ConfirmUnavailable" : "AppRules.Declined");
                return false;
            }
            AppRulesCommandResult result = await _connection!.SetAppRulesAsync(revision, edited, userConsent: true);
            success = result.Success;
            if (!success)
                SetMessage(result.ErrorCode == IpcErrorCode.Conflict ? "AppRules.Conflict" : "AppRules.CommandFailed", result.Error ?? string.Empty);
        }
        catch (Exception ex)
        {
            SetMessage("AppRules.CommandFailed", ex.Message);
        }
        finally
        {
            SetBusy(false);
            if (!success) RefreshRows(); // back to what the service has
        }
        return success;
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        RaiseStateChanged();
    }

    private void SetMessage(string key, string detail = "")
    {
        (_messageKey, _messageDetail) = (key, detail);
        OnPropertyChanged(nameof(Message));
    }

    private void RaiseStateChanged()
    {
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(ShowsEmptyText));
        OnPropertyChanged(nameof(UnavailableText));
        OnPropertyChanged(nameof(NoticeText));
        AddCommand.RaiseCanExecuteChanged();
        BrowseCommand.RaiseCanExecuteChanged();
    }

    private void RefreshRows()
    {
        foreach (AppRuleRowViewModel row in Rows) row.Show(row.Rule);
    }

    private string Label(string key, string value) => string.Format(CultureInfo.InvariantCulture, _loc.Get(key), value);

    public void Dispose() => _loc.PropertyChanged -= _locHandler;
}
