using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using MultiLAN.Core.Engine;
using MultiLAN.Core.Ipc;
using MultiLAN.Desktop;
using MultiLAN.Desktop.Controls;
using MultiLAN.Desktop.Localization;
using MultiLAN.Presentation.Localization;
using MultiLAN.Presentation.Nics;
using MultiLAN.Presentation.Services;
using MultiLAN.Presentation.Services.Ipc;
using MultiLAN.Presentation.Throughput;
using MultiLAN.Presentation.ViewModels;

namespace MultiLAN.Throughput.WpfSoak;

internal sealed class DashboardHost(
    Observation progress,
    TimeSpan? pauseIpcAfter,
    TimeSpan? strategyDelay,
    CancellationToken stop,
    TaskCompletionSource<Outcome> outcome,
    ConcurrentQueue<string> errors)
{
    private readonly G2Transport _transport = new(progress, pauseIpcAfter, strategyDelay);

    public bool IpcPauseObserved => _transport.PauseObserved;

    public void Run()
    {
        try
        {
            ShowDashboard();
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // Stop can arrive while WPF is still opening.
        }
        catch (Exception error)
        {
            ReportError(error);
        }
    }

    private void ShowDashboard()
    {
        // Load the product window and resource dictionaries without running App.OnStartup,
        // which attaches real IPC, NIC inventory, WinINET, startup registration and tray hooks.
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string theme in new[] { "Light", "Shared" })
        {
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"/MultiLAN.Desktop;component/Themes/{theme}.xaml", UriKind.Relative),
            });
        }

        Dispatcher dispatcher = app.Dispatcher;
        app.DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            ReportError(e.Exception);
            app.Shutdown();
        };

        LocalizationProvider.Current.Language = AppLanguage.English;
        var connection = new IpcServiceConnection(transport: _transport);
        using var dashboard = new DashboardViewModel(
            new MockNicInventory(), connection, LocalizationProvider.Current,
            action => dispatcher.Invoke(action, DispatcherPriority.Normal, stop),
            applyUpdateInterval: interval => connection.PollInterval = interval,
            defer: action => dispatcher.BeginInvoke(DispatcherPriority.Background, action));
        var window = new MainWindow
        {
            DataContext = dashboard,
            Title = "VELOCIX throughput soak (G2 mock)",
        };
        // Closing or minimizing invalidates the continuous display interval.
        window.Closed += (_, _) =>
        {
            if (!stop.IsCancellationRequested)
            {
                outcome.TrySetResult(new("interrupted", 2, "Dashboard window closed."));
                app.Shutdown();
            }
        };
        window.StateChanged += (_, _) =>
        {
            if (window.WindowState == WindowState.Minimized && !stop.IsCancellationRequested)
            {
                outcome.TrySetResult(new("interrupted", 2, "Dashboard window minimized."));
                app.Shutdown();
            }
        };

        using CancellationTokenRegistration shutdown = stop.Register(() =>
            dispatcher.BeginInvoke(DispatcherPriority.Send, (Action)app.Shutdown));
        Task? connect = null;
        DependencyPropertyDescriptor? chartProperty = null;
        ThroughputChartControl? receive = null;
        ThroughputChartControl? send = null;
        EventHandler? onChartChanged = null;
        DependencyPropertyDescriptor? enabledProperty = null;
        ComboBox? strategyChoice = null;
        EventHandler? onStrategyEnabled = null;
        try
        {
            stop.ThrowIfCancellationRequested();
            window.Show();
            window.UpdateLayout();

            FrameworkElement[] elements = Visuals(window).OfType<FrameworkElement>().ToArray();
            ComboBox range = Bound<ComboBox>(elements, Selector.SelectedItemProperty, "SelectedRange");
            receive = Bound<ThroughputChartControl>(elements, ThroughputChartControl.ChartProperty, "ReceivedChart");
            send = Bound<ThroughputChartControl>(elements, ThroughputChartControl.ChartProperty, "SentChart");
            var model = dashboard.Throughput;
            ThroughputRangeOption day = model.Ranges.Single(option => option.Range == TimeSpan.FromHours(24));
            range.SetCurrentValue(Selector.SelectedItemProperty, day);
            range.BringIntoView();
            send.BringIntoView();
            window.UpdateLayout();
            if (model.SelectedRange != day || range.SelectedItem != day || !IsInViewport(receive) || !IsInViewport(send))
                throw new InvalidOperationException("Both WPF plots and the 24-hour selection must be ready.");

            bool queued = false;
            TimeSpan? previousSample = null;
            chartProperty = DependencyPropertyDescriptor.FromProperty(
                ThroughputChartControl.ChartProperty, typeof(ThroughputChartControl));
            onChartChanged = (_, _) =>
            {
                if (queued) return;
                queued = true;
                // Let both bindings and WPF's normal layout/render work run first. Count one
                // observation per new measured interval, even if both chart properties changed.
                dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
                {
                    queued = false;
                    if (model.SelectedRange != day || range.SelectedItem != day)
                        throw new InvalidOperationException("The WPF range changed during observation.");
                    if (!IsInViewport(receive) || !IsInViewport(send))
                        throw new InvalidOperationException("A WPF plot is no longer laid out and visible.");

                    if (receive.Chart is not { HasData: true } rx || send.Chart is not { HasData: true } tx ||
                        !ReferenceEquals(rx, model.ReceivedChart) || !ReferenceEquals(tx, model.SentChart) ||
                        model.History.Count == 0)
                        return;

                    ThroughputSample sample = model.History[^1];
                    if (sample.Total is not { ReceivedBitsPerSecond: > 0, SentBitsPerSecond: > 0 } ||
                        sample.Time == previousSample)
                        return;

                    if (previousSample is null &&
                        (VisualTreeHelper.GetDrawing(receive) is null || VisualTreeHelper.GetDrawing(send) is null))
                        throw new InvalidOperationException("WPF did not produce drawing content for both plots.");

                    previousSample = sample.Time;
                    progress.ChartUpdated();
                });
            };
            chartProperty.AddValueChanged(receive, onChartChanged);
            chartProperty.AddValueChanged(send, onChartChanged);

            // The selector is enabled once the service has answered what its strategy is.
            TextBlock activeStrategy = Bound<TextBlock>(elements, TextBlock.TextProperty, "ActiveText");
            strategyChoice = Bound<ComboBox>(elements, UIElement.IsEnabledProperty, "CanChoose");
            enabledProperty = DependencyPropertyDescriptor.FromProperty(UIElement.IsEnabledProperty, typeof(ComboBox));
            onStrategyEnabled = (_, _) => dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
            {
                if (strategyChoice.IsEnabled && connection.Current.EngineStrategy is not null &&
                    activeStrategy.Text == dashboard.EngineStrategy.ActiveText)
                    progress.StrategyShown();
            });
            enabledProperty.AddValueChanged(strategyChoice, onStrategyEnabled);

            progress.DisplayReady();
            connect = Task.Run(async () =>
            {
                await connection.ConnectAsync(stop);
                stop.ThrowIfCancellationRequested();
                if (connection.Current.Availability != ServiceAvailability.Connected)
                    throw new InvalidOperationException(connection.Current.Detail);
                connection.StartPolling();
            });
            _ = connect.ContinueWith(task => ReportError(task.Exception!.GetBaseException()),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);

            app.Run();
        }
        finally
        {
            if (onChartChanged is not null)
            {
                chartProperty!.RemoveValueChanged(receive!, onChartChanged);
                chartProperty.RemoveValueChanged(send!, onChartChanged);
            }

            if (onStrategyEnabled is not null)
                enabledProperty!.RemoveValueChanged(strategyChoice!, onStrategyEnabled);

            if (!dispatcher.HasShutdownStarted)
                app.Shutdown();

            // Wait for connection startup before disposal so it cannot start polling after
            // disposal. The UI dispatcher is already shutting down, releasing pending invokes.
            try { connect?.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception) when (connect is { IsFaulted: true }) { /* Reported by the continuation. */ }
            connection.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private void ReportError(Exception error)
    {
        errors.Enqueue(error.ToString());
        outcome.TrySetResult(new("error", 1, "The dashboard or mock connection reported an exception."));
    }

    private static bool IsInViewport(ThroughputChartControl control)
    {
        if (!control.IsVisible || control.ActualWidth <= 0 || control.ActualHeight <= 0)
            return false;

        DependencyObject? ancestor = VisualTreeHelper.GetParent(control);
        while (ancestor is not null and not ScrollContentPresenter)
            ancestor = VisualTreeHelper.GetParent(ancestor);

        if (ancestor is not ScrollContentPresenter viewport) return false;
        Rect bounds = control.TransformToAncestor(viewport).TransformBounds(new Rect(control.RenderSize));
        var visible = new Rect(viewport.RenderSize);
        visible.Inflate(1, 1); // Allow subpixel layout rounding at the viewport edge.
        return visible.Contains(bounds);
    }

    private static T Bound<T>(IEnumerable<FrameworkElement> elements, DependencyProperty property, string path)
        where T : FrameworkElement => elements.OfType<T>().Single(element =>
            BindingOperations.GetBinding(element, property)?.Path.Path == path);

    private static IEnumerable<DependencyObject> Visuals(DependencyObject root)
    {
        yield return root;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (DependencyObject child in Visuals(VisualTreeHelper.GetChild(root, i)))
                yield return child;
    }

    // Same scripted IIpcTransport boundary and sample fixture as G2M-11 / VELO-257.
    // Advance the cumulative counters at each poll to produce positive RX and TX rates.
    private sealed class G2Transport(Observation progress, TimeSpan? pauseIpcAfter, TimeSpan? strategyDelay) : IIpcTransport
    {
        private readonly Stopwatch _uptime = Stopwatch.StartNew();
        private int _requests;
        private volatile bool _pauseObserved;

        public bool PauseObserved => _pauseObserved;

        public async Task<IpcResponse> RequestAsync(IpcRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (request.Method == IpcMethods.Statistics && pauseIpcAfter is { } pause &&
                progress.Read().DisplayElapsed >= pause)
            {
                _pauseObserved = true;
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            }

            // Every strategy answer is late; all other methods keep answering at once.
            if (request.Method == IpcMethods.EngineStrategy && strategyDelay is { } delay)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            return IpcResponse.Success(request.Id, request.Method switch
            {
                IpcMethods.Status => new IpcStatusResult
                {
                    State = IpcServiceState.Running,
                    Version = "0.1.0",
                    UptimeSeconds = (long)_uptime.Elapsed.TotalSeconds,
                    CandidateNicCount = 2,
                    AccelerationActive = false,
                },
                IpcMethods.Nics => new IpcNicListResult { Nics = [] },
                IpcMethods.Statistics => Statistics(),
                IpcMethods.ProxyStatus => new IpcProxyStatusResult { State = IpcProxyState.Disabled },
                IpcMethods.EngineStrategy => MockServiceConnection.SampleStrategy(saved: null),
                _ => throw new InvalidOperationException($"Unexpected mock IPC method: {request.Method}."),
            });
        }

        private EngineStatistics Statistics()
        {
            EngineStatistics sample = MockServiceConnection.SampleStatistics();
            long step = Interlocked.Increment(ref _requests);
            NicStatistics[] counters = sample.PerNic.Select(nic => new NicStatistics
            {
                NicName = nic.NicName,
                InterfaceIndex = nic.InterfaceIndex,
                LocalAddress = nic.LocalAddress,
                BytesReceived = nic.BytesReceived + step * 1_000_000,
                BytesSent = nic.BytesSent + step * 250_000,
            }).ToArray();
            return new EngineStatistics
            {
                GeneratedAtUtc = sample.GeneratedAtUtc,
                Strategy = sample.Strategy,
                Failures = sample.Failures,
                PerNic = counters,
                TotalBytesReceived = counters.Sum(nic => nic.BytesReceived),
                TotalBytesSent = counters.Sum(nic => nic.BytesSent),
            };
        }
    }
}
