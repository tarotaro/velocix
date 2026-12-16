using System.Windows;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Theming;
using MultiLAN.Presentation.Localization;

namespace MultiLAN.Desktop;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    // Theme and language are view-level concerns; toggling them here keeps the view model free
    // of WPF/UI policy.
    private void OnToggleTheme(object sender, RoutedEventArgs e) => ThemeManager.Toggle();

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        LocalizationManager loc = LocalizationProvider.Current;
        loc.Language = loc.Language == AppLanguage.Japanese ? AppLanguage.English : AppLanguage.Japanese;
    }
}
