using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MultiLAN.Core.Engine;
using MultiLAN.Desktop.Controls;
using MultiLAN.Desktop.Localization;
using MultiLAN.Desktop.Views;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Throughput;
using MultiLAN.Presentation.ViewModels;

namespace MultiLAN.Throughput.WpfSmoke;

internal static class Program
{
    private const int Day = 86_400;
    private const int Bucket = 120;
    private const int FirstExpiry = Day + Bucket;
    private const int RollingFrames = 241;
    private const double ZeroBucket = 3_600;
    private const double MissingBucket = 3_720;
    private static readonly DateTimeOffset Epoch = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<string> NoVirtualNics = new();
    private static readonly string[] NicNames = ["Smoke Ethernet A", "Smoke Ethernet B"];
    private static readonly (int Rx, int Tx)[] BytesPerSecond = [(1_000_000, 250_000), (500_000, 125_000)];

    [STAThread]
    private static int Main()
    {
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            using var identity = WindowsIdentity.GetCurrent();
            Require(!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator),
                "Run the smoke test in a non-elevated Windows session.");
            Console.WriteLine($"OS={Environment.OSVersion.Version}; runtime={Environment.Version}; " +
                $"CPU={Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER")}; " +
                $"logical processors={Environment.ProcessorCount}; non-elevated STA");

            Run();
            Console.WriteLine("PASS: 24-hour WPF throughput smoke");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Run()
    {
        // Use the deployed resource dictionaries without running the product's startup
        // (IPC, tray and proxy administration).
        var app = new Application();
        foreach (string theme in new[] { "Light", "Shared" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/MultiLAN.Desktop;component/Themes/{theme}.xaml", UriKind.Relative)
            });
        LocalizationProvider.Current.Language = AppLanguage.English;
        using var model = new ThroughputViewModel(LocalizationProvider.Current);
        var dashboard = new DashboardView { DataContext = new { Throughput = model } };
        using var host = new HwndSource(new HwndSourceParameters("Throughput smoke", 1200, 900)
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, hidden
        }) { RootVisual = dashboard };
        Flush(dashboard);

        ComboBox range = Bound<ComboBox>(dashboard, Selector.SelectedItemProperty, "SelectedRange");
        TextBlock resolution = Bound<TextBlock>(dashboard, TextBlock.TextProperty, "ResolutionText");
        ThroughputChartControl receive = Bound<ThroughputChartControl>(dashboard,
            ThroughputChartControl.ChartProperty, "ReceivedChart");
        ThroughputChartControl send = Bound<ThroughputChartControl>(dashboard,
            ThroughputChartControl.ChartProperty, "SentChart");
        range.BringIntoView();
        Flush(dashboard);
        ThroughputRangeOption shortRange = model.SelectedRange;
        Console.WriteLine($"WPF chart layout: RX {receive.ActualWidth:F1}x{receive.ActualHeight:F1} DIP; " +
            $"TX {send.ActualWidth:F1}x{send.ActualHeight:F1} DIP; 96 DPI bitmap targets.");
        Require(shortRange.Range == TimeSpan.FromMinutes(1) && ReferenceEquals(range.SelectedItem, shortRange),
            "The dashboard must start with the one-minute selection.");

        var feed = new SnapshotFeed(model);
        var fill = Stopwatch.StartNew();
        feed.At(0);
        for (int second = 1; second <= Day - 1; second++)
        {
            int factor = second <= Bucket ? 10 : second > ZeroBucket - Bucket && second <= ZeroBucket ? 0 : 1;
            feed.At(second, factor, missing: second > ZeroBucket && second <= MissingBucket);
        }

        feed.At(Day - 0.5);
        feed.At(Day + 0.5, factor: 3); // 0.5 s in each adjacent 2-minute bucket
        Console.WriteLine($"Fill: {feed.Snapshots:N0} snapshots through t={feed.Now:F1}s in {fill.Elapsed.TotalSeconds:F2}s.");

        var dayRange = model.Ranges.Single(option => option.Range == TimeSpan.FromHours(24));
        Observe("1 min -> 24 h", () => range.SelectedItem = dayRange, dashboard, receive, send);
        Require(ReferenceEquals(model.SelectedRange, dayRange) && dayRange.Label == "24 hours",
            "The dashboard selector must update the view model to 24 hours.");
        Require(resolution.IsVisible && resolution.Text ==
            "In this range, each point is an average over 120 seconds. The history is cleared when the app exits.",
            "Expected the visible 120-second average annotation.");
        CheckNewest(receive, send, feed.Now, 36_000_000, 9_000_000);
        CheckRates(receive, feed.Now, Day - Bucket / 2, Day, 12_100_000, 8_066_666.666666667, 4_033_333.333333333);

        foreach (ThroughputChartControl control in new[] { receive, send })
        {
            ChartSeries total = control.Chart!.Series.Single(series => series.Slot == ChartSeries.TotalSlot);
            // 720 completed buckets, one missing and one new open bucket.
            Require(total.Segments.Sum(segment => segment.Count) == Day / Bucket,
                "Expected a full day's worth of plotted bucket endpoints.");
        }
        CheckZeroAndGap(receive, feed.Now, 12_000_000);
        CheckZeroAndGap(send, feed.Now, 3_000_000);
        Console.WriteLine("Display: 120-second annotation, RX/TX averages, measured zero, missing bucket, and partial coverage verified.");

        for (double second = Day + 1.5; second < FirstExpiry; second++)
            feed.At(second);
        Flush(dashboard);
        CheckFirst(receive, feed.Now, retained: true, expectedAxisMax: 200_000_000);
        feed.At(FirstExpiry);
        Flush(dashboard);
        CheckFirst(receive, feed.Now, retained: true, expectedAxisMax: 200_000_000);
        CheckNewest(receive, send, feed.Now, 12_100_000, 3_025_000);
        feed.At(FirstExpiry + 1);
        Flush(dashboard);
        CheckFirst(receive, feed.Now, retained: false, expectedAxisMax: 20_000_000);
        CheckNewest(receive, send, feed.Now, 12_000_000, 3_000_000);
        Console.WriteLine("Retention: first bucket present at t=86519.5s and 86520s, expired at 86521s; RX axis rescaled.");

        var updateTimes = new List<double>(RollingFrames);
        var renderTimes = new List<double>(RollingFrames);
        for (int i = 0; i < RollingFrames; i++)
        {
            int factor = i % 2 == 0 ? 3 : 1;
            DateTimeOffset? previous = receive.Chart?.Inspect(1)?.TimestampUtc;
            var timer = Stopwatch.StartNew();
            feed.At(FirstExpiry + 2 + i, factor);
            Flush(dashboard);
            updateTimes.Add(timer.Elapsed.TotalMilliseconds);
            timer.Restart();
            Render(receive);
            Render(send);
            renderTimes.Add(timer.Elapsed.TotalMilliseconds);
            Require(receive.Chart?.Inspect(1)?.TimestampUtc == Epoch.AddSeconds(feed.Now) &&
                send.Chart?.Inspect(1)?.TimestampUtc == Epoch.AddSeconds(feed.Now) &&
                previous == Epoch.AddSeconds(feed.Now - 1), $"Latest edge did not follow t={feed.Now}.");
        }

        // The final open bucket contains one 3x interval and one 1x interval.
        CheckNewest(receive, send, feed.Now, 24_000_000, 6_000_000);
        CheckZeroAndGap(receive, feed.Now, 12_000_000);
        Report("Rolling update + bindings/layout", updateTimes);
        Report("Rolling RX + TX bitmap render", renderTimes);

        Observe("24 h -> 1 min", () => range.SelectedItem = shortRange, dashboard, receive, send);
        Require(receive.Chart?.BucketLength is null && send.Chart?.BucketLength is null &&
            resolution.Text.Length == 0, "Short range must show raw data and clear the average annotation.");
        CheckNewest(receive, send, feed.Now, 36_000_000, 9_000_000);
        Observe("1 min -> 24 h again", () => range.SelectedItem = dayRange, dashboard, receive, send);
        CheckNewest(receive, send, feed.Now, 24_000_000, 6_000_000);
        Require(ReferenceEquals(range.SelectedItem, dayRange) && resolution.Text.Contains("120 seconds"),
            "Expected the 24-hour average annotation after switching back.");
        Console.WriteLine($"Latest edge: RX and TX followed all {RollingFrames} updates and both range switches.");
    }

    private static void CheckFirst(ThroughputChartControl control, double now, bool retained, double expectedAxisMax)
    {
        ThroughputChart chart = control.Chart!;
        ChartSeries total = chart.Series.Single(series => series.Slot == ChartSeries.TotalSlot);
        ChartPoint first = total.Segments[0][0];
        double firstEnd = retained ? Bucket : 2 * Bucket;
        Near(first.X, PlotX(now, firstEnd), "Oldest rendered point X");
        Near(first.Y * chart.MaxBitsPerSecond, retained ? 120_000_000 : 12_000_000, "Oldest point rate");
        Require(chart.Inspect(first.X)?.TimestampUtc == Epoch.AddSeconds(firstEnd), "Oldest point timestamp.");
        Near(chart.MaxBitsPerSecond, expectedAxisMax, "Receive axis maximum around expiry");
        Require(TotalPaths(control).Any(geometry => Math.Abs(geometry.Bounds.Left - first.X * control.ActualWidth) < 0.1),
            "WPF total path must start at the oldest retained point.");
    }

    private static void CheckNewest(ThroughputChartControl receive, ThroughputChartControl send,
        double time, double rx, double tx)
    {
        foreach ((ThroughputChartControl control, double expected) in new[] { (receive, rx), (send, tx) })
        {
            ThroughputChart chart = control.Chart!;
            ChartInspection data = chart.Inspect(1) ?? throw new InvalidOperationException("No sample at latest edge.");
            Require(data.X == 1 && data.TimestampUtc == Epoch.AddSeconds(time), "Latest sample must occupy the right edge.");
            Near(data.Values[0].BitsPerSecond, expected, "Latest sample total");
            Near(data.Values[1].BitsPerSecond, expected * 2 / 3, "Latest NIC A rate");
            Near(data.Values[2].BitsPerSecond, expected / 3, "Latest NIC B rate");
            ChartPoint last = chart.Series.Single(s => s.Slot == ChartSeries.TotalSlot).Segments[^1][^1];
            Require(last.X == 1, "Total series must draw to the latest edge.");
            Near(last.Y * chart.MaxBitsPerSecond, expected, "Latest plotted rate");
        }
    }

    private static void CheckRates(ThroughputChartControl control, double now, double at, double end,
        double total, double nicA, double nicB)
    {
        ChartInspection data = control.Chart!.Inspect(PlotX(now, at)) ??
            throw new InvalidOperationException("Expected an averaged sample.");
        Require(data.TimestampUtc == Epoch.AddSeconds(end) && data.Values.All(value => !value.IsPartial),
            "Unexpected bucket timestamp or completeness.");
        Near(data.Values[0].BitsPerSecond, total, "Averaged total");
        Near(data.Values.Single(v => v.Name == NicNames[0]).BitsPerSecond, nicA, "Averaged NIC A");
        Near(data.Values.Single(v => v.Name == NicNames[1]).BitsPerSecond, nicB, "Averaged NIC B");
    }

    private static void CheckZeroAndGap(ThroughputChartControl control, double now, double normal)
    {
        ThroughputChart chart = control.Chart!;
        CheckRates(control, now, ZeroBucket - Bucket / 2, ZeroBucket, 0, 0, 0);
        ChartInspection? missing = chart.Inspect(PlotX(now, MissingBucket - Bucket / 2));
        Require(missing?.TimestampUtc == Epoch.AddSeconds(MissingBucket) &&
            missing.Values.Count == 3 && missing.Values.All(value => value.BitsPerSecond is null),
            "Missing bucket must have no numeric values for total or either NIC.");

        ChartInspection? recovery = chart.Inspect(PlotX(now, MissingBucket + Bucket / 2));
        Require(recovery?.TimestampUtc == Epoch.AddSeconds(MissingBucket + Bucket) &&
            recovery.Values.All(value => value.IsPartial), "Recovery bucket must be marked partial.");
        Near(recovery!.Values[0].BitsPerSecond, normal, "Average over measured recovery time");
        Require(chart.Series.Count == 3, "Expected both NICs and the total.");
        foreach (ChartSeries series in chart.Series)
        {
            double zeroX = PlotX(now, ZeroBucket);
            double gapX = PlotX(now, MissingBucket - Bucket / 2);
            Require(series.Segments.Any(segment => segment.Any(p => Math.Abs(p.X - zeroX) < 1e-9 && p.Y == 0)),
                $"Series {series.Slot} must contain a plotted zero.");
            Require(series.Segments.All(segment => segment[0].X > gapX || segment[^1].X < gapX),
                $"Series {series.Slot} must break its line across the missing bucket.");
        }

        double zeroPixel = PlotX(now, ZeroBucket) * control.ActualWidth;
        double gapPixel = PlotX(now, MissingBucket - Bucket / 2) * control.ActualWidth;
        Geometry[] paths = TotalPaths(control);
        Require(paths.Any(path => Math.Abs(path.Bounds.Right - zeroPixel) < 0.1 &&
            Math.Abs(path.Bounds.Bottom - control.ActualHeight) < 0.1), "WPF zero must reach the plot baseline.");
        Require(paths.All(path => path.Bounds.Right < gapPixel || path.Bounds.Left > gapPixel),
            "WPF total geometry must leave the missing bucket blank.");

        CheckHover(control, PlotX(now, ZeroBucket - Bucket / 2), "0 bps");
        CheckHover(control, PlotX(now, MissingBucket - Bucket / 2), "Not measured");
    }

    private static void CheckHover(ThroughputChartControl control, double x, string rate)
    {
        // A test-only seam for the real hover handler. This avoids moving the system cursor.
        const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
        Type type = typeof(ThroughputChartControl);
        var text = (TextBlock)type.GetField("_hoverText", privateInstance)!.GetValue(control)!;
        try
        {
            type.GetMethod("ShowHover", privateInstance)!.Invoke(control,
                [new Point(x * control.ActualWidth, control.ActualHeight / 2), true]);
            string[] lines = text.Text.Split(Environment.NewLine);
            Require(lines.Length == 5 && lines[1] == "Average for a 120-second bucket" &&
                lines[2] == $"Total (sum of physical NICs)  {rate}" && lines[3] == $"{NicNames[0]}  {rate}" &&
                lines[4] == $"{NicNames[1]}  {rate}", $"Unexpected WPF hover text: {text.Text}");
        }
        finally
        {
            type.GetMethod("ClearHover", privateInstance)!.Invoke(control, null);
        }
    }

    private static Geometry[] TotalPaths(ThroughputChartControl control)
    {
        Require(control.TotalBrush is not null, "The dashboard must resolve the total series brush.");
        return VisualTreeHelper.GetDrawing(control)?.Children.OfType<GeometryDrawing>()
            .Where(drawing => drawing.Pen?.Brush == control.TotalBrush && drawing.Geometry is StreamGeometry)
            .Select(drawing => drawing.Geometry).ToArray() ?? [];
    }

    private static double PlotX(double now, double at) => (at - (now - Day)) / Day;

    private static void Observe(string label, Action change, DashboardView dashboard,
        ThroughputChartControl receive, ThroughputChartControl send)
    {
        var timer = Stopwatch.StartNew();
        change();
        Flush(dashboard);
        double update = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        Render(receive);
        Render(send);
        Console.WriteLine($"{label}: selection + bindings/layout {update:F2} ms; both bitmap renders {timer.Elapsed.TotalMilliseconds:F2} ms.");
    }

    private static void Flush(FrameworkElement root)
    {
        root.UpdateLayout();
        root.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }

    private static void Render(ThroughputChartControl control)
    {
        Require(control.IsVisible && control.ActualWidth > 0 && control.ActualHeight > 0,
            "Expected a laid-out WPF chart.");
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(control.ActualWidth),
            (int)Math.Ceiling(control.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(control);
        Require(VisualTreeHelper.GetDrawing(control)?.Children.Count > 4, "Chart did not draw any data.");
    }

    private static void Report(string label, List<double> times)
    {
        times.Sort();
        Console.WriteLine($"{label}: n={times.Count}; median={times[times.Count / 2]:F2} ms; " +
            $"p95={times[(int)Math.Ceiling(times.Count * 0.95) - 1]:F2} ms; max={times[^1]:F2} ms.");
    }

    private static T Bound<T>(DependencyObject root, DependencyProperty property, string path)
        where T : DependencyObject
        => Descendants(root).OfType<T>().Single(element =>
            BindingOperations.GetBinding(element, property)?.Path?.Path == path);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (DependencyObject descendant in Descendants(child))
                yield return descendant;
        }
    }

    private static void Near(double? actual, double expected, string label)
        => Require(actual is { } value && Math.Abs(value - expected) < Math.Max(1e-9, Math.Abs(expected) * 1e-9),
            $"{label}: expected {expected:G}, got {actual?.ToString("G") ?? "missing"}.");

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private sealed class SnapshotFeed(ThroughputViewModel model)
    {
        private readonly long[] _received = new long[2];
        private readonly long[] _sent = new long[2];

        public double Now { get; private set; }
        public int Snapshots { get; private set; }

        public void At(double seconds, int factor = 1, bool missing = false)
        {
            var nics = new NicStatistics[NicNames.Length];
            for (int i = 0; i < nics.Length; i++)
            {
                _received[i] += (long)((seconds - Now) * BytesPerSecond[i].Rx * factor);
                _sent[i] += (long)((seconds - Now) * BytesPerSecond[i].Tx * factor);
                nics[i] = new NicStatistics
                {
                    NicName = NicNames[i], LocalAddress = $"192.0.2.{i + 1}", InterfaceIndex = i + 1,
                    BytesReceived = _received[i], BytesSent = _sent[i],
                };
            }

            Now = seconds;
            Snapshots++;
            DateTimeOffset timestamp = Epoch.AddSeconds(seconds);
            model.Update(new ServiceSnapshot
            {
                Availability = missing ? ServiceAvailability.Unavailable : ServiceAvailability.Connected,
                MonotonicTime = TimeSpan.FromSeconds(seconds),
                TimestampUtc = timestamp,
                ServiceUptimeSeconds = (long)seconds,
                Statistics = missing ? null : new EngineStatistics
                {
                    GeneratedAtUtc = timestamp, Strategy = "WPF smoke", PerNic = nics, Failures = [],
                },
            }, NoVirtualNics);
        }
    }
}