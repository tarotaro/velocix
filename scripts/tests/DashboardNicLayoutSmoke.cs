#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property PublishAot=false
#:project ../../src/MultiLAN.Desktop/MultiLAN.Desktop.csproj

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Views;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.ViewModels;

// Run on Windows: dotnet run --file scripts/tests/DashboardNicLayoutSmoke.cs -c Release
internal static class DashboardNicLayoutSmoke
{
    [STAThread]
    private static void Main()
    {
        var app = new Application();
        foreach (string dictionary in new[] { "Light", "Shared" })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/MultiLAN.Desktop;component/Themes/{dictionary}.xaml")
            });
        }

        var localizer = LocalizationProvider.Current;
        foreach (var language in new[] { AppLanguage.English, AppLanguage.Japanese })
        foreach (bool connected in new[] { true, false })
        {
            IServiceConnection service = connected ? new MockServiceConnection() : new UnavailableServiceConnection();
            string missingKey = connected ? "Stats.NotReported" : "Stats.Unavailable";
            localizer.Language = language;
            using var vm = new DashboardViewModel(new MockNicInventory(), service, localizer);
            var dashboard = new DashboardView { DataContext = vm, UseLayoutRounding = true };
            VisualTreeHelper.SetRootDpi(dashboard, new DpiScale(1, 1));
            dashboard.Measure(new Size(1680, 720));
            dashboard.Arrange(new Rect(0, 0, 1680, 720));
            dashboard.UpdateLayout();

            var list = Descendants(dashboard).OfType<ListView>().Single();
            var headers = Descendants(list).OfType<GridViewColumnHeader>()
                .Where(header => header.Role == GridViewColumnHeaderRole.Normal).ToArray();
            var selectionHeader = headers.Single(header => header.Content is TextBlock text
                && text.Text == localizer.Get("Nic.Selection.Use"));
            CheckLastCharacterFits((TextBlock)selectionHeader.Content, selectionHeader, list);

            var excludedRow = Descendants(list).OfType<ListViewItem>()
                .Single(row => row.Content is NicRowViewModel nic && !nic.IsCandidate);
            var missingCells = Descendants(excludedRow).OfType<TextBlock>()
                .Where(text => text.Text == localizer.Get(missingKey)).ToArray();
            if (missingCells.Length != 3)
                throw new InvalidOperationException($"Expected {missingKey} in the Tx, Rx and RTT cells in {language}.");

            var statisticsKeys = new[] { "Nic.Sent", "Nic.Received", "Nic.TcpRtt" };
            for (int index = 0; index < statisticsKeys.Length; index++)
            {
                string label = localizer.Get(statisticsKeys[index]);
                var header = headers.Single(header => header.Content is TextBlock text && text.Text == label);
                CheckLastCharacterFits(missingCells[index], header, list);
            }

            Console.WriteLine($"PASS {language}: NIC selection header and {missingKey} in the Tx, Rx and RTT cells.");
        }
    }

    private static void CheckLastCharacterFits(TextBlock text, GridViewColumnHeader header, Visual list)
    {
        var lastCharacter = text.ContentEnd.GetCharacterRect(LogicalDirection.Backward);
        var visibleColumn = header.TransformToAncestor(list).TransformBounds(new Rect(header.RenderSize));
        var position = text.TransformToAncestor(list).TransformBounds(lastCharacter);
        if (position.IsEmpty || position.Left < visibleColumn.Left || position.Right > visibleColumn.Right + 0.5
            || lastCharacter.Bottom > text.ActualHeight + 0.5)
            throw new InvalidOperationException($"Text is clipped in its NIC column: {text.Text}");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }
}
