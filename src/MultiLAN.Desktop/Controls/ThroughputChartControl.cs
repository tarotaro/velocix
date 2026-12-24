using System.Windows;
using System.Windows.Media;
using MultiLAN.Presentation.Throughput;

namespace MultiLAN.Desktop.Controls;

/// <summary>
/// Strokes a <see cref="ThroughputChart"/>. All data decisions (scaling, gaps, colors per NIC)
/// are made in the presentation layer; this only maps plot space to device-independent pixels.
/// Brushes are dependency properties so <c>DynamicResource</c> re-colors it on a theme switch.
/// </summary>
public sealed class ThroughputChartControl : FrameworkElement
{
    private const double SeriesThickness = 2;
    private const double TotalThickness = 2.5;

    public static readonly DependencyProperty ChartProperty = Register<ThroughputChart>(nameof(Chart));
    public static readonly DependencyProperty GridBrushProperty = Register<Brush>(nameof(GridBrush));
    public static readonly DependencyProperty TotalBrushProperty = Register<Brush>(nameof(TotalBrush));
    public static readonly DependencyProperty Series1BrushProperty = Register<Brush>(nameof(Series1Brush));
    public static readonly DependencyProperty Series2BrushProperty = Register<Brush>(nameof(Series2Brush));
    public static readonly DependencyProperty Series3BrushProperty = Register<Brush>(nameof(Series3Brush));
    public static readonly DependencyProperty Series4BrushProperty = Register<Brush>(nameof(Series4Brush));
    public static readonly DependencyProperty Series5BrushProperty = Register<Brush>(nameof(Series5Brush));
    public static readonly DependencyProperty Series6BrushProperty = Register<Brush>(nameof(Series6Brush));
    public static readonly DependencyProperty OtherBrushProperty = Register<Brush>(nameof(OtherBrush));

    public ThroughputChart? Chart { get => (ThroughputChart?)GetValue(ChartProperty); set => SetValue(ChartProperty, value); }
    public Brush? GridBrush { get => (Brush?)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush? TotalBrush { get => (Brush?)GetValue(TotalBrushProperty); set => SetValue(TotalBrushProperty, value); }
    public Brush? Series1Brush { get => (Brush?)GetValue(Series1BrushProperty); set => SetValue(Series1BrushProperty, value); }
    public Brush? Series2Brush { get => (Brush?)GetValue(Series2BrushProperty); set => SetValue(Series2BrushProperty, value); }
    public Brush? Series3Brush { get => (Brush?)GetValue(Series3BrushProperty); set => SetValue(Series3BrushProperty, value); }
    public Brush? Series4Brush { get => (Brush?)GetValue(Series4BrushProperty); set => SetValue(Series4BrushProperty, value); }
    public Brush? Series5Brush { get => (Brush?)GetValue(Series5BrushProperty); set => SetValue(Series5BrushProperty, value); }
    public Brush? Series6Brush { get => (Brush?)GetValue(Series6BrushProperty); set => SetValue(Series6BrushProperty, value); }

    /// <summary>Shared by every NIC beyond the sixth: colors are never recycled.</summary>
    public Brush? OtherBrush { get => (Brush?)GetValue(OtherBrushProperty); set => SetValue(OtherBrushProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;

        var gridPen = new Pen(GridBrush, 1);
        foreach (double y in new[] { 0, height / 2, height })
            dc.DrawLine(gridPen, new Point(0, y), new Point(width, y));

        foreach (ChartSeries series in Chart?.Series ?? Array.Empty<ChartSeries>())
        {
            Brush? brush = BrushFor(series.Slot);
            double thickness = series.Slot == ChartSeries.TotalSlot ? TotalThickness : SeriesThickness;
            var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
            Point Map(ChartPoint p) => new(p.X * width, (1 - p.Y) * height);

            foreach (IReadOnlyList<ChartPoint> segment in series.Segments)
            {
                if (segment.Count == 1)
                {
                    // A lone measurement between two gaps has no line to draw.
                    dc.DrawEllipse(brush, null, Map(segment[0]), thickness, thickness);
                    continue;
                }

                var geometry = new StreamGeometry();
                using (StreamGeometryContext line = geometry.Open())
                {
                    line.BeginFigure(Map(segment[0]), isFilled: false, isClosed: false);
                    line.PolyLineTo(segment.Skip(1).Select(Map).ToList(), isStroked: true, isSmoothJoin: true);
                }
                geometry.Freeze();
                dc.DrawGeometry(null, pen, geometry);
            }
        }
    }

    private Brush? BrushFor(int slot) => slot switch
    {
        ChartSeries.TotalSlot => TotalBrush,
        0 => Series1Brush,
        1 => Series2Brush,
        2 => Series3Brush,
        3 => Series4Brush,
        4 => Series5Brush,
        5 => Series6Brush,
        _ => OtherBrush,
    };

    private static DependencyProperty Register<T>(string name) => DependencyProperty.Register(
        name, typeof(T), typeof(ThroughputChartControl),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
}
