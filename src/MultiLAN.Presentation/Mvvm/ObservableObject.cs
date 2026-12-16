using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MultiLAN.Presentation.Mvvm;

/// <summary>
/// Minimal <see cref="INotifyPropertyChanged"/> base for view models. Lives in the
/// cross-platform presentation layer (no WPF dependency) so view-model logic is
/// unit-testable on any OS.
/// </summary>
public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    /// <summary>
    /// Sets <paramref name="field"/> to <paramref name="value"/> and raises
    /// <see cref="PropertyChanged"/> when the value actually changed. Returns true when a
    /// change was made.
    /// </summary>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}
