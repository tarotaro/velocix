using System.Windows;

namespace MultiLAN.Desktop.Theming;

/// <summary>Light / dark theme selection for the dashboard.</summary>
public enum AppTheme
{
    Light,
    Dark,
}

/// <summary>
/// Swaps the active theme ResourceDictionary (merged dictionary index 0 in App.xaml) at
/// runtime. Styles reference theme brushes via <c>DynamicResource</c>, so replacing the
/// dictionary re-colours the whole UI live.
/// </summary>
public static class ThemeManager
{
    private static readonly Uri LightUri = new("pack://application:,,,/Themes/Light.xaml", UriKind.Absolute);
    private static readonly Uri DarkUri = new("pack://application:,,,/Themes/Dark.xaml", UriKind.Absolute);

    public static AppTheme Current { get; private set; } = AppTheme.Light;

    public static void Apply(AppTheme theme)
    {
        Application app = Application.Current;
        if (app is null) return;

        var dict = new ResourceDictionary { Source = theme == AppTheme.Dark ? DarkUri : LightUri };

        // Index 0 is reserved for the active theme (see App.xaml ordering).
        if (app.Resources.MergedDictionaries.Count == 0)
            app.Resources.MergedDictionaries.Add(dict);
        else
            app.Resources.MergedDictionaries[0] = dict;

        Current = theme;
    }

    public static void Toggle() => Apply(Current == AppTheme.Light ? AppTheme.Dark : AppTheme.Light);
}
