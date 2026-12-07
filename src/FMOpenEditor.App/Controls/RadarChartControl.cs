using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FMOpenEditor.Core.Editing;

namespace FMOpenEditor.App.Controls;

/// <summary>
/// Lightweight vector-rendered 8-axis attribute polygon (radar) chart with optional second-player overlay.
/// Renders cleanly in Day &amp; Night themes with zero external charting dependencies.
/// </summary>
public sealed class RadarChartControl : Control
{
    public static readonly StyledProperty<IReadOnlyList<RadarAxis>?> AxesProperty =
        AvaloniaProperty.Register<RadarChartControl, IReadOnlyList<RadarAxis>?>(nameof(Axes));

    public static readonly StyledProperty<IReadOnlyList<RadarAxis>?> CompareAxesProperty =
        AvaloniaProperty.Register<RadarChartControl, IReadOnlyList<RadarAxis>?>(nameof(CompareAxes));

    public static readonly StyledProperty<IBrush?> PrimaryBrushProperty =
        AvaloniaProperty.Register<RadarChartControl, IBrush?>(nameof(PrimaryBrush));

    public static readonly StyledProperty<IBrush?> SecondaryBrushProperty =
        AvaloniaProperty.Register<RadarChartControl, IBrush?>(nameof(SecondaryBrush));

    static RadarChartControl()
    {
        AffectsRender<RadarChartControl>(AxesProperty, CompareAxesProperty, PrimaryBrushProperty, SecondaryBrushProperty);
    }

    public IReadOnlyList<RadarAxis>? Axes
    {
        get => GetValue(AxesProperty);
        set => SetValue(AxesProperty, value);
    }

    public IReadOnlyList<RadarAxis>? CompareAxes
    {
        get => GetValue(CompareAxesProperty);
        set => SetValue(CompareAxesProperty, value);
    }

    public IBrush? PrimaryBrush
    {
        get => GetValue(PrimaryBrushProperty);
        set => SetValue(PrimaryBrushProperty, value);
    }

    public IBrush? SecondaryBrush
    {
        get => GetValue(SecondaryBrushProperty);
        set => SetValue(SecondaryBrushProperty, value);
    }

    private Color ResolveColor(string resourceKey, Color fallback)
    {
        if (this.TryFindResource(resourceKey, ActualThemeVariant, out var res))
        {
            if (res is ISolidColorBrush scb) return scb.Color;
            if (res is Color c) return c;
        }
        return fallback;
    }

    public override void Render(DrawingContext ctx)
    {
        base.Render(ctx);
        var axes = Axes;
        if (axes is null || axes.Count < 3) return;

        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 60 || h < 60) return;

        var cx = w / 2.0;
        var cy = h / 2.0;
        var labelPad = 42.0;
        var radius = Math.Max(20.0, Math.Min(w, h) / 2.0 - labelPad);
        var n = axes.Count;

        var gridColor = ResolveColor("HairlineBrush", Color.FromArgb(80, 148, 163, 184));
        if (gridColor.A < 35) gridColor = Color.FromArgb(60, gridColor.R, gridColor.G, gridColor.B);
        var mutedColor = ResolveColor("MutedBrush", Color.FromRgb(148, 163, 184));
        var primaryColor = PrimaryBrush is ISolidColorBrush pb
            ? pb.Color
            : ResolveColor("AccentBrush", Color.FromRgb(99, 102, 241));
        var secondaryColor = SecondaryBrush is ISolidColorBrush sb
            ? sb.Color
            : Color.FromRgb(16, 185, 129); // Emerald

        var gridPen = new Pen(new SolidColorBrush(gridColor), 1.0);
        var spokePen = new Pen(new SolidColorBrush(Color.FromArgb((byte)(gridColor.A * 0.75), gridColor.R, gridColor.G, gridColor.B)), 1.0);

        Point Vertex(int index, double fraction)
        {
            var angle = -Math.PI / 2.0 + index * (2.0 * Math.PI / n);
            return new Point(cx + Math.Cos(angle) * radius * fraction, cy + Math.Sin(angle) * radius * fraction);
        }

        // 1. Concentric rings (25%, 50%, 75%, 100%)
        for (var ring = 1; ring <= 4; ring++)
        {
            var frac = ring / 4.0;
            var geom = BuildPolygon(n, i => Vertex(i, frac));
            ctx.DrawGeometry(null, gridPen, geom);
        }

        // 2. Spokes
        var center = new Point(cx, cy);
        for (var i = 0; i < n; i++)
            ctx.DrawLine(spokePen, center, Vertex(i, 1.0));

        // 3. Secondary overlay polygon (Player B in Compare)
        if (CompareAxes is { Count: > 0 } compare && compare.Count == n)
            DrawSeries(ctx, compare, secondaryColor, Vertex);

        // 4. Primary polygon (Player A / Profile)
        DrawSeries(ctx, axes, primaryColor, Vertex);

        // 5. Perimeter axis labels & values
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
        var labelBrush = new SolidColorBrush(mutedColor);
        var showSingleValues = CompareAxes is null || CompareAxes.Count != n;
        for (var i = 0; i < n; i++)
        {
            var angle = -Math.PI / 2.0 + i * (2.0 * Math.PI / n);
            var text = showSingleValues
                ? $"{axes[i].Label} {axes[i].Value:0.#}"
                : axes[i].Label;
            var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, 10.5, labelBrush);
            var lx = cx + Math.Cos(angle) * (radius + 14.0);
            var ly = cy + Math.Sin(angle) * (radius + 12.0);
            // Align horizontally based on side of the polygon so labels never overlap the chart.
            var cos = Math.Cos(angle);
            var x = cos > 0.25 ? lx : cos < -0.25 ? lx - ft.Width : lx - ft.Width / 2.0;
            var sin = Math.Sin(angle);
            var y = sin > 0.35 ? ly : sin < -0.35 ? ly - ft.Height : ly - ft.Height / 2.0;
            x = Math.Clamp(x, 2, Math.Max(2, w - ft.Width - 2));
            y = Math.Clamp(y, 2, Math.Max(2, h - ft.Height - 2));
            ctx.DrawText(ft, new Point(x, y));
        }
    }

    private static void DrawSeries(DrawingContext ctx, IReadOnlyList<RadarAxis> series, Color color, Func<int, double, Point> vertex)
    {
        var n = series.Count;
        var fill = new SolidColorBrush(Color.FromArgb(62, color.R, color.G, color.B));
        var stroke = new Pen(new SolidColorBrush(color), 2.0, lineJoin: PenLineJoin.Round);
        var dotBrush = new SolidColorBrush(color);

        var pts = new Point[n];
        for (var i = 0; i < n; i++)
        {
            var frac = series[i].Max > 0 ? Math.Clamp(series[i].Value / series[i].Max, 0.05, 1.0) : 0.05;
            pts[i] = vertex(i, frac);
        }
        var geom = BuildPolygon(n, i => pts[i]);
        ctx.DrawGeometry(fill, stroke, geom);
        for (var i = 0; i < n; i++)
            ctx.DrawEllipse(dotBrush, null, pts[i], 3.2, 3.2);
    }

    private static StreamGeometry BuildPolygon(int count, Func<int, Point> pointAt)
    {
        var geom = new StreamGeometry();
        using var g = geom.Open();
        g.BeginFigure(pointAt(0), isFilled: true);
        for (var i = 1; i < count; i++) g.LineTo(pointAt(i));
        g.EndFigure(isClosed: true);
        return geom;
    }
}
