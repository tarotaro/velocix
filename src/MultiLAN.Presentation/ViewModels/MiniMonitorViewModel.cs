using MultiLAN.Presentation.Mvvm;
using MultiLAN.Presentation.Settings;

namespace MultiLAN.Presentation.ViewModels;

/// <summary>
/// State of the mini monitor window. Every change is stored, so the window comes back as it was.
/// The figures it shows are the dashboard's own.
/// </summary>
public sealed class MiniMonitorViewModel : ObservableObject, IDisposable
{
    private readonly GuiSettingsSession _settings;

    public MiniMonitorViewModel(GuiSettingsSession settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        RestoreCommand = new RelayCommand(Restore);
        _settings.Changed += OnSettingsChanged;
    }

    private MiniMonitorSettings State => _settings.Current.MiniMonitor;

    public bool IsVisible { get => State.IsVisible; set => Change(State with { IsVisible = value }); }
    public bool AlwaysOnTop { get => State.AlwaysOnTop; set => Change(State with { AlwaysOnTop = value }); }
    public bool ClickThrough { get => State.ClickThrough; set => Change(State with { ClickThrough = value }); }

    /// <summary>
    /// Answer to a Win32 window message: HTTRANSPARENT to a hit test while clicks pass through,
    /// null when the message must be handled as usual.
    /// </summary>
    public nint? AnswerHitTest(int message)
    {
        const int hitTest = 0x84; // WM_NCHITTEST
        const nint transparent = -1; // HTTRANSPARENT
        return message == hitTest && ClickThrough ? transparent : null;
    }

    public int MinOpacityPercent => MiniMonitorSettings.MinOpacityPercent;
    public int OpacityPercent { get => State.OpacityPercent; set => Change(State with { OpacityPercent = value }); }
    public double Opacity => State.OpacityPercent / 100.0;

    /// <summary>Saved top-left corner in physical pixels; null = default position.</summary>
    public ScreenPoint? Position { get => State.Position; set => Change(State with { Position = value }); }

    /// <summary>
    /// Brings the window back into reach: visible, opaque, on top, clickable, default position.
    /// </summary>
    public RelayCommand RestoreCommand { get; }

    /// <summary>The window must move to its default position now.</summary>
    public event EventHandler? PlacementReset;

    private void Restore()
    {
        Change(new MiniMonitorSettings { IsVisible = true, OpacityPercent = 100 });
        PlacementReset?.Invoke(this, EventArgs.Empty);
    }

    private void Change(MiniMonitorSettings state)
    {
        if (state != State) _settings.Update(s => s with { MiniMonitor = state });
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => OnPropertyChanged(string.Empty);

    public void Dispose() => _settings.Changed -= OnSettingsChanged;
}
