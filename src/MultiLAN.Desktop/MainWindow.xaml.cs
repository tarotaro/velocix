using System.Windows;
using MultiLAN.Desktop.Theming;

namespace MultiLAN.Desktop;

public partial class MainWindow : Window
{
    public MainWindow() => InitializeComponent();

    private void OnToggleTheme(object sender, RoutedEventArgs e) => ThemeManager.Toggle();
}
