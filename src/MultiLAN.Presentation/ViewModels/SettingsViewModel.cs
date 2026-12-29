using System.ComponentModel;
using System.Globalization;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Settings;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>The update interval setting, and the outcome of loading/saving the settings file.</summary>
public sealed class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly GuiSettingsSession _settings;
    private readonly ILocalizer _loc;
    private readonly Action<TimeSpan> _applyInterval;
    private readonly PropertyChangedEventHandler _locHandler;
    private string _intervalText;

    /// <param name="applyInterval">Puts an interval into effect; called with the stored one right away.</param>
    public SettingsViewModel(GuiSettingsSession settings, ILocalizer localizer, Action<TimeSpan> applyInterval)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _loc = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _applyInterval = applyInterval ?? throw new ArgumentNullException(nameof(applyInterval));
        _intervalText = Format(settings.Current.UpdateIntervalSeconds);
        ToggleLanguageCommand = new RelayCommand(ToggleLanguage);
        ApplyIntervalCommand = new RelayCommand(ApplyInterval, () => CanApplyInterval);

        _locHandler = (_, _) => OnPropertyChanged(string.Empty);
        _loc.PropertyChanged += _locHandler;
        _settings.Changed += OnSettingsChanged;
        _applyInterval(UpdateInterval);
    }

    /// <summary>The interval in effect.</summary>
    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(_settings.Current.UpdateIntervalSeconds);

    /// <summary>The edited text; takes effect only through <see cref="ApplyIntervalCommand"/>.</summary>
    public string IntervalText
    {
        get => _intervalText;
        set
        {
            if (!SetProperty(ref _intervalText, value ?? string.Empty)) return;
            OnPropertyChanged(nameof(IntervalError));
            OnPropertyChanged(nameof(CanApplyInterval));
            ApplyIntervalCommand.RaiseCanExecuteChanged();
        }
    }

    public string IntervalError => ParseInterval() is null ? IntervalRangeText : string.Empty;

    public string IntervalRangeText => string.Format(CultureInfo.InvariantCulture, _loc.Get("Settings.Interval.Range"),
        Format(GuiSettings.MinUpdateIntervalSeconds), Format(GuiSettings.MaxUpdateIntervalSeconds));

    public string IntervalStateText => string.Format(CultureInfo.InvariantCulture, _loc.Get("Settings.Interval.State"),
        Format(_settings.Current.UpdateIntervalSeconds));

    public bool CanApplyInterval => ParseInterval() is { } seconds && seconds != _settings.Current.UpdateIntervalSeconds;

    public RelayCommand ApplyIntervalCommand { get; }

    /// <summary>Why the settings could not be loaded or saved; empty when there is no problem.</summary>
    public string ProblemText => _settings.Problem is { } problem
        ? string.Format(CultureInfo.InvariantCulture,
            _loc.Get(problem.IsSaveFailure ? "Settings.SaveFailed" : "Settings.LoadFailed"), problem.Reason)
        : string.Empty;

    public RelayCommand ToggleLanguageCommand { get; }

    private void ToggleLanguage()
    {
        var language = _loc.Language == AppLanguage.Japanese ? AppLanguage.English : AppLanguage.Japanese;
        _loc.Language = language;
        _settings.Update(s => s with { Language = language });
    }

    private void ApplyInterval()
    {
        if (!CanApplyInterval || ParseInterval() is not { } seconds) return;
        _settings.Update(s => s with { UpdateIntervalSeconds = seconds });
        _applyInterval(UpdateInterval);
    }

    // Invariant on purpose: "0,5" must be rejected, not read as 5.
    private double? ParseInterval()
        => double.TryParse(_intervalText, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite,
               CultureInfo.InvariantCulture, out double seconds) && GuiSettings.IsValidUpdateInterval(seconds)
            ? seconds
            : null;

    private static string Format(double seconds) => seconds.ToString("0.###", CultureInfo.InvariantCulture);

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ProblemText));
        OnPropertyChanged(nameof(IntervalStateText));
        OnPropertyChanged(nameof(CanApplyInterval));
        ApplyIntervalCommand.RaiseCanExecuteChanged();
    }

    public void Dispose()
    {
        _loc.PropertyChanged -= _locHandler;
        _settings.Changed -= OnSettingsChanged;
    }
}
