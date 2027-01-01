#:property TargetFramework=net10.0-windows
#:property UseWPF=true
#:property UseWindowsForms=true
#:property PublishAot=false
#:project ../../src/MultiLAN.Desktop/MultiLAN.Desktop.csproj

using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MultiLAN.Core.Ipc;
using MultiLAN.Core.Net.Proxy.SystemProxy;
using MultiLAN.Desktop.Tray;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Settings;
using MultiLAN.Presentation.ViewModels;
using System.Windows.Forms;

// Run on Windows with dotnet run --file scripts/tests/TrayLanguageSmoke.cs
internal static class TrayLanguageSmoke
{
    [STAThread]
    private static void Main()
    {
        var window = new System.Windows.Window();
        var loc = new LocalizationManager();
        var proxy = new RecordingProxy();
        using var mini = new MiniMonitorViewModel(new GuiSettingsSession());
        // VELO-291: the tray stops through the coordinator. An unknown connection state (null
        // snapshot) still attempts the (idempotent, stop-only) service stop — review point ① —
        // and then runs the WinINET restore synchronously, so the StopCount check below stays
        // deterministic after PerformClick().
        var stopCoordinator = new AccelerationStopCoordinator(() => null, new UnusedProxyControl(), proxy);
        using var tray = new VelocixTrayIcon(window, stopCoordinator, loc, mini);
        var icon = (NotifyIcon)typeof(VelocixTrayIcon)
            .GetField("_icon", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tray)!;
        using var menu = icon.ContextMenuStrip!;
        var items = menu.Items.Cast<ToolStripItem>().ToArray();
        string?[] keys = ["Tray.Open", "Tray.StopAcceleration", null, "Mini.Show",
            "Mini.ClickThrough", "Mini.Restore", null, "Tray.Exit"];

        mini.IsVisible = false;
        mini.ClickThrough = false;
        foreach (var language in new[] { AppLanguage.Japanese, AppLanguage.English, AppLanguage.Japanese })
        {
            loc.Language = language;
            menu.Show(new System.Drawing.Point(0, 0));
            Check(menu.Visible && items.Length == keys.Length, "menu opening and length");
            Check(menu.Items.Cast<ToolStripItem>().SequenceEqual(items), "item identity and order");
            for (int i = 0; i < keys.Length; i++)
            {
                Check(keys[i] is string key ? items[i].Text == loc.Get(key)
                    : items[i] is ToolStripSeparator, $"item {i} in {language}");
            }
            Check(((ToolStripMenuItem)items[3]).Checked == mini.IsVisible, "visibility check");
            Check(((ToolStripMenuItem)items[4]).Checked == mini.ClickThrough, "click-through check");
            menu.Close();
            if (language == AppLanguage.English)
            {
                items[5].PerformClick();
                Check(mini.IsVisible && !mini.ClickThrough, "restore");
            }
            else
            {
                bool visible = mini.IsVisible, clickThrough = mini.ClickThrough;
                items[3].PerformClick();
                items[4].PerformClick();
                Check(mini.IsVisible != visible && mini.ClickThrough != clickThrough, "toggles");
            }
        }
        items[0].PerformClick();
        Check(window.IsVisible, "open window");
        items[1].PerformClick();
        Check(proxy.StopCount == 1, "stop acceleration");
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        items[7].PerformClick();
        Check(closed, "exit");
        Console.WriteLine("PASS: Japanese -> English -> Japanese, menu order, checks and six actions");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed) throw new InvalidOperationException(description);
    }

    private sealed class RecordingProxy : ISystemProxyControl
    {
        public int StopCount { get; private set; }
        public bool IsSupported => true;
        public SystemProxyStatus GetStatus() => throw new NotSupportedException();
        public SystemProxyApplyResult Enable(string server, bool consent) => throw new NotSupportedException();
        public SystemProxyRestoreResult Disable()
        {
            StopCount++;
            return new(SystemProxyRestoreOutcome.NothingToRestore, null, null, "");
        }
    }

    /// <summary>
    /// Fake for the coordinator's service side. The start method is a tripwire: the stop-only
    /// tray path must NEVER start the proxy, however stale the snapshot is. The stop method
    /// answers with a completed success — an unknown connection state still attempts the stop
    /// (review point ①), and the stop is idempotent (an already-stopped proxy counts too).
    /// </summary>
    private sealed class UnusedProxyControl : IProxyControlConnection
    {
        public Task<ProxyCommandResult> StartProxyAsync(int port, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The tray stop path must never start the proxy.");

        public Task<ProxyCommandResult> StopProxyAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(ProxyCommandResult.Ok(new IpcProxyStatusResult { State = IpcProxyState.Disabled, Port = 0 }));
    }
}
