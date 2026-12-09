using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Siua.Services;

namespace Siua.Controls;

public enum UsageChartVariant
{
    Bar,
    Area,
    Line,
    Sparkline
}

public enum UsageChartAccent
{
    BlueLilac,
    Indigo,
    Lilac
}

/// <summary>融合 AffectUI Metering Chart 柔和蓝紫渐变与 Trend Chart 多模式趋势/对比/微缩图的统一用量图表控件。</summary>
public sealed class TuiUsageChart : Control
{
    public static readonly StyledProperty<UsageChartVariant> VariantProperty =
        AvaloniaProperty.Register<TuiUsageChart, UsageChartVariant>(nameof(Variant), UsageChartVariant.Bar);

    public static readonly StyledProperty<UsageChartAccent> AccentPresetProperty =
        AvaloniaProperty.Register<TuiUsageChart, UsageChartAccent>(nameof(AccentPreset), UsageChartAccent.BlueLilac);

    public static readonly StyledProperty<IReadOnlyList<double>?> ValuesProperty =
        AvaloniaProperty.Register<TuiUsageChart, IReadOnlyList<double>?>(nameof(Values));

    public static readonly StyledProperty<IReadOnlyList<double>?> PreviousValuesProperty =
        AvaloniaProperty.Register<TuiUsageChart, IReadOnlyList<double>?>(nameof(PreviousValues));

    public static readonly StyledProperty<IReadOnlyList<string>?> LabelsProperty =
        AvaloniaProperty.Register<TuiUsageChart, IReadOnlyList<string>?>(nameof(Labels));

    public static readonly StyledProperty<IReadOnlyList<string>?> TooltipsProperty =
        AvaloniaProperty.Register<TuiUsageChart, IReadOnlyList<string>?>(nameof(Tooltips));

    public static readonly StyledProperty<string> UnitSuffixProperty =
        AvaloniaProperty.Register<TuiUsageChart, string>(nameof(UnitSuffix), string.Empty);

    public static readonly StyledProperty<string> EmptyTextProperty =
        AvaloniaProperty.Register<TuiUsageChart, string>(nameof(EmptyText), "暂无 AI 调用记录，启用自动答题后将实时统计");

    private int _hoveredIndex = -1;
    private EventHandler? _themeHandler;

    static TuiUsageChart()
    {
        AffectsRender<TuiUsageChart>(
            VariantProperty,
            AccentPresetProperty,
            ValuesProperty,
            PreviousValuesProperty,
            LabelsProperty,
            TooltipsProperty,
            UnitSuffixProperty,
            EmptyTextProperty);
    }

    public UsageChartVariant Variant
    {
        get => GetValue(VariantProperty);
        set => SetValue(VariantProperty, value);
    }

    public UsageChartAccent AccentPreset
    {
        get => GetValue(AccentPresetProperty);
        set => SetValue(AccentPresetProperty, value);
    }

    public IReadOnlyList<double>? Values
    {
        get => GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    public IReadOnlyList<double>? PreviousValues
    {
        get => GetValue(PreviousValuesProperty);
        set => SetValue(PreviousValuesProperty, value);
    }

    public IReadOnlyList<string>? Labels
    {
        get => GetValue(LabelsProperty);
        set => SetValue(LabelsProperty, value);
    }

    public IReadOnlyList<string>? Tooltips
    {
        get => GetValue(TooltipsProperty);
        set => SetValue(TooltipsProperty, value);
    }

    public string UnitSuffix
    {
        get => GetValue(UnitSuffixProperty);
        set => SetValue(UnitSuffixProperty, value);
    }

    public string EmptyText
    {
        get => GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public TuiUsageChart()
    {
        ClipToBounds = true;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Application.Current is { } app && _themeHandler is null)
        {
            _themeHandler = (_, _) => InvalidateVisual();
            app.ActualThemeVariantChanged += _themeHandler;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (Application.Current is { } app && _themeHandler is not null)
        {
            app.ActualThemeVariantChanged -= _themeHandler;
            _themeHandler = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (Variant == UsageChartVariant.Sparkline || Values is not { Count: > 0 } values)
            return;

        Rect plot = GetMainPlotRect();
        Point pos = e.GetPosition(this);
        if (plot.Width <= 0 || !plot.Contains(pos))
        {
            SetHoveredIndex(-1);
            return;
        }

        int count = values.Count;
        int nextIndex;
        if (Variant == UsageChartVariant.Bar || count == 1)
        {
            double step = plot.Width / count;
            nextIndex = Math.Clamp((int)((pos.X - plot.Left) / step), 0, count - 1);
        }
        else
        {
            double step = plot.Width / (count - 1);
            nextIndex = Math.Clamp((int)Math.Round((pos.X - plot.Left) / step), 0, count - 1);
        }

        SetHoveredIndex(nextIndex);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetHoveredIndex(-1);
    }

    private void SetHoveredIndex(int index)
    {
        if (_hoveredIndex == index)
            return;
        _hoveredIndex = index;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 4 || Bounds.Height <= 4)
            return;

        bool isDark = ResolveIsDarkTheme();
        IReadOnlyList<double> values = Values ?? Array.Empty<double>();

        if (Variant == UsageChartVariant.Sparkline)
        {
            RenderSparkline(context, values, isDark);
            return;
        }

        RenderMainChart(context, values, isDark);
    }

    private void RenderSparkline(DrawingContext context, IReadOnlyList<double> values, bool isDark)
    {
        Rect plot = new(2, 4, Math.Max(0, Bounds.Width - 4), Math.Max(0, Bounds.Height - 8));
        if (plot.Width <= 4 || plot.Height <= 4)
            return;

        (Color startColor, Color endColor, Color highlightColor) = GetAccentColors(isDark);

        if (values.Count == 0)
        {
            var flatPen = new Pen(new SolidColorBrush(Color.FromArgb(isDark ? (byte)60 : (byte)50, startColor.R, startColor.G, startColor.B)), 1.5);
            context.DrawLine(flatPen, new Point(plot.Left, plot.Bottom - 2), new Point(plot.Right, plot.Bottom - 2));
            return;
        }

        double maxVal = 0;
        for (int i = 0; i < values.Count; i++)
            maxVal = Math.Max(maxVal, Math.Max(0, values[i]));

        if (maxVal <= 0)
        {
            var flatPen = new Pen(new SolidColorBrush(Color.FromArgb(isDark ? (byte)75 : (byte)65, startColor.R, startColor.G, startColor.B)), 1.6);
            context.DrawLine(flatPen, new Point(plot.Left, plot.Bottom - 2), new Point(plot.Right, plot.Bottom - 2));
            return;
        }

        var points = BuildSeriesPoints(values, plot, maxVal, alignCenters: false);
        var strokeBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(startColor, 0),
                new GradientStop(endColor, 1)
            }
        };

        var fillGeometry = BuildSmoothAreaGeometry(points, plot.Bottom);
        var fillBrush = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(isDark ? (byte)70 : (byte)58, startColor.R, startColor.G, startColor.B), 0),
                new GradientStop(Color.FromArgb(0, endColor.R, endColor.G, endColor.B), 1)
            }
        };
        context.DrawGeometry(fillBrush, null, fillGeometry);

        var lineGeometry = BuildSmoothLineGeometry(points);
        context.DrawGeometry(null, new Pen(strokeBrush, 1.75, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), lineGeometry);

        Point last = points[^1];
        context.DrawEllipse(new SolidColorBrush(highlightColor), null, last, 2.6, 2.6);
    }

    private void RenderMainChart(DrawingContext context, IReadOnlyList<double> values, bool isDark)
    {
        Rect plot = GetMainPlotRect();
        if (plot.Width <= 20 || plot.Height <= 20)
            return;

        IReadOnlyList<double>? prevValues = PreviousValues;
        double rawMax = 0;
        bool hasAnyData = false;
        for (int i = 0; i < values.Count; i++)
        {
            double v = Math.Max(0, values[i]);
            if (v > 0) hasAnyData = true;
            rawMax = Math.Max(rawMax, v);
        }
        if (prevValues is not null && Variant != UsageChartVariant.Bar)
        {
            for (int i = 0; i < prevValues.Count; i++)
            {
                double v = Math.Max(0, prevValues[i]);
                if (v > 0) hasAnyData = true;
                rawMax = Math.Max(rawMax, v);
            }
        }

        double axisMax = hasAnyData ? ComputeNiceAxisMax(rawMax) : 100;

        Color subtleColor = ResolveResourceColor("TuiSubtle", isDark ? Color.Parse("#8A8A8A") : Color.Parse("#707070"));
        Color textColor = ResolveResourceColor("TuiText", isDark ? Color.Parse("#EDEDED") : Color.Parse("#1C1C1C"));
        Color lineColor = isDark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(22, 0, 0, 0);
        Color prevLineColor = isDark ? Color.FromArgb(95, 160, 160, 175) : Color.FromArgb(105, 110, 115, 130);

        var subtleBrush = new SolidColorBrush(subtleColor);
        var gridPen = new Pen(new SolidColorBrush(lineColor), 1, new DashStyle([3, 4], 0));
        var baselinePen = new Pen(new SolidColorBrush(isDark ? Color.FromArgb(36, 255, 255, 255) : Color.FromArgb(30, 0, 0, 0)), 1);
        Typeface uiTypeface = Typeface.Default;

        // 3 horizontal intervals (0, 1/3, 2/3, 1)
        const int gridSteps = 3;
        for (int s = 0; s <= gridSteps; s++)
        {
            double ratio = s / (double)gridSteps;
            double y = plot.Bottom - plot.Height * ratio;
            context.DrawLine(s == 0 ? baselinePen : gridPen, new Point(plot.Left, y), new Point(plot.Right, y));

            string yLabel = FormatAxisTick(axisMax * ratio);
            var ft = new FormattedText(yLabel, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, uiTypeface, 10.5, subtleBrush);
            context.DrawText(ft, new Point(Math.Max(0, plot.Left - ft.Width - 8), y - ft.Height / 2));
        }

        // X-axis date ticks (up to 3 evenly spaced labels so they never overlap)
        DrawXAxisLabels(context, plot, values.Count, subtleBrush, uiTypeface);

        if (!hasAnyData)
        {
            var emptyFt = new FormattedText(EmptyText, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, uiTypeface, 12, subtleBrush);
            context.DrawText(emptyFt, new Point(
                plot.Left + Math.Max(0, (plot.Width - emptyFt.Width) / 2),
                plot.Top + Math.Max(0, (plot.Height - emptyFt.Height) / 2)));
            return;
        }

        if (values.Count == 0)
            return;

        (Color startColor, Color endColor, Color highlightColor) = GetAccentColors(isDark);

        if (Variant == UsageChartVariant.Bar)
        {
            DrawBarSeries(context, plot, values, axisMax, startColor, endColor, highlightColor, isDark);
        }
        else
        {
            if (prevValues is { Count: > 1 } && prevValues.Count == values.Count)
            {
                var prevPoints = BuildSeriesPoints(prevValues, plot, axisMax, alignCenters: false);
                var prevGeom = BuildSmoothLineGeometry(prevPoints);
                var prevPen = new Pen(new SolidColorBrush(prevLineColor), 1.4, new DashStyle([4, 4], 0), PenLineCap.Round, PenLineJoin.Round);
                context.DrawGeometry(null, prevPen, prevGeom);
            }

            var points = BuildSeriesPoints(values, plot, axisMax, alignCenters: false);
            if (Variant == UsageChartVariant.Area)
            {
                var areaGeom = BuildSmoothAreaGeometry(points, plot.Bottom);
                var areaBrush = new LinearGradientBrush
                {
                    StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                    EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                    GradientStops =
                    {
                        new GradientStop(Color.FromArgb(isDark ? (byte)76 : (byte)64, startColor.R, startColor.G, startColor.B), 0),
                        new GradientStop(Color.FromArgb(isDark ? (byte)22 : (byte)18, endColor.R, endColor.G, endColor.B), 0.72),
                        new GradientStop(Color.FromArgb(0, endColor.R, endColor.G, endColor.B), 1)
                    }
                };
                context.DrawGeometry(areaBrush, null, areaGeom);
            }

            var strokeBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0.5, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 0.5, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(startColor, 0),
                    new GradientStop(endColor, 0.78),
                    new GradientStop(highlightColor, 1)
                }
            };
            var lineGeom = BuildSmoothLineGeometry(points);
            context.DrawGeometry(null, new Pen(strokeBrush, 2.2, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), lineGeom);

            if (_hoveredIndex >= 0 && _hoveredIndex < points.Count)
            {
                Point hp = points[_hoveredIndex];
                var guidePen = new Pen(new SolidColorBrush(Color.FromArgb(isDark ? (byte)80 : (byte)60, highlightColor.R, highlightColor.G, highlightColor.B)), 1, new DashStyle([2, 3], 0));
                context.DrawLine(guidePen, new Point(hp.X, plot.Top), new Point(hp.X, plot.Bottom));
                context.DrawEllipse(new SolidColorBrush(ResolveResourceColor("TuiSurface", isDark ? Color.Parse("#1F1F1F") : Colors.White)), null, hp, 5.2, 5.2);
                context.DrawEllipse(new SolidColorBrush(highlightColor), null, hp, 3.6, 3.6);
            }
        }

        if (_hoveredIndex >= 0 && _hoveredIndex < values.Count)
            DrawTooltip(context, plot, values, isDark, textColor, subtleColor, uiTypeface);
    }

    private void DrawBarSeries(
        DrawingContext context,
        Rect plot,
        IReadOnlyList<double> values,
        double axisMax,
        Color startColor,
        Color endColor,
        Color highlightColor,
        bool isDark)
    {
        int count = values.Count;
        double slotWidth = plot.Width / count;
        double barWidth = Math.Clamp(slotWidth * 0.54, 4.0, 22.0);
        double cornerRadius = Math.Min(barWidth / 2.0, 6.0);

        for (int i = 0; i < count; i++)
        {
            double val = Math.Max(0, values[i]);
            double x = plot.Left + i * slotWidth + (slotWidth - barWidth) / 2.0;
            bool isLast = i == count - 1;
            bool isHovered = i == _hoveredIndex;

            if (isHovered)
            {
                var slotRect = new Rect(plot.Left + i * slotWidth + 1, plot.Top, Math.Max(2, slotWidth - 2), plot.Height);
                var hoverBg = new SolidColorBrush(isDark ? Color.FromArgb(14, 255, 255, 255) : Color.FromArgb(10, 0, 0, 0));
                context.DrawRectangle(hoverBg, null, new RoundedRect(slotRect, 6));
            }

            if (val <= 0)
            {
                // Subtle dot on zero days so the timeline rhythm stays intact
                var stubRect = new Rect(x, plot.Bottom - 2, barWidth, 2);
                var stubColor = Color.FromArgb(isDark ? (byte)32 : (byte)26, startColor.R, startColor.G, startColor.B);
                context.DrawRectangle(new SolidColorBrush(stubColor), null, new RoundedRect(stubRect, 1));
                continue;
            }

            double ratio = Math.Clamp(val / axisMax, 0, 1);
            double height = Math.Max(5.0, plot.Height * ratio);
            double top = plot.Bottom - height;
            var barRect = new Rect(x, top, barWidth, height);

            double t = count <= 1 ? 1.0 : i / (double)(count - 1);
            Color baseColor = isLast ? highlightColor : LerpColor(startColor, endColor, t);
            if (isHovered && !isLast)
                baseColor = LerpColor(baseColor, highlightColor, 0.55);

            byte topAlpha = isLast || isHovered ? (byte)255 : (byte)(isDark ? 215 : 225);
            byte bottomAlpha = isLast || isHovered ? (byte)(isDark ? 190 : 210) : (byte)(isDark ? 105 : 120);

            var brush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0.5, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0.5, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(topAlpha, baseColor.R, baseColor.G, baseColor.B), 0),
                    new GradientStop(Color.FromArgb(bottomAlpha, baseColor.R, baseColor.G, baseColor.B), 1)
                }
            };

            context.DrawRectangle(brush, null, new RoundedRect(barRect, cornerRadius, cornerRadius, 3, 3));
        }
    }

    private void DrawXAxisLabels(DrawingContext context, Rect plot, int count, IBrush brush, Typeface typeface)
    {
        if (Labels is not { Count: > 0 } labels || count == 0)
            return;

        int[] indices = count switch
        {
            1 => [0],
            2 => [0, 1],
            _ => [0, count / 2, count - 1]
        };

        foreach (int idx in indices)
        {
            if (idx < 0 || idx >= labels.Count)
                continue;

            string text = labels[idx];
            if (string.IsNullOrWhiteSpace(text))
                continue;

            var ft = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10.5, brush);
            double centerX = Variant == UsageChartVariant.Bar || count == 1
                ? plot.Left + (idx + 0.5) * (plot.Width / count)
                : plot.Left + idx * (plot.Width / (count - 1));

            double x = centerX - ft.Width / 2.0;
            x = Math.Clamp(x, plot.Left, Math.Max(plot.Left, plot.Right - ft.Width));
            context.DrawText(ft, new Point(x, plot.Bottom + 7));
        }
    }

    private void DrawTooltip(
        DrawingContext context,
        Rect plot,
        IReadOnlyList<double> values,
        bool isDark,
        Color textColor,
        Color subtleColor,
        Typeface typeface)
    {
        int idx = _hoveredIndex;
        string title = Labels is not null && idx < Labels.Count ? Labels[idx] : $"#{idx + 1}";
        string detail = Tooltips is not null && idx < Tooltips.Count && !string.IsNullOrWhiteSpace(Tooltips[idx])
            ? Tooltips[idx]
            : $"{AiUsageService.FormatCompactNumber(values[idx])}{UnitSuffix}";

        var titleFt = new FormattedText(title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(typeface.FontFamily, FontStyle.Normal, FontWeight.SemiBold), 11, new SolidColorBrush(textColor));
        var detailFt = new FormattedText(detail, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 11, new SolidColorBrush(subtleColor));

        double boxWidth = Math.Max(titleFt.Width, detailFt.Width) + 20;
        double boxHeight = titleFt.Height + detailFt.Height + 14;

        double anchorX = Variant == UsageChartVariant.Bar || values.Count <= 1
            ? plot.Left + (idx + 0.5) * (plot.Width / Math.Max(1, values.Count))
            : plot.Left + idx * (plot.Width / (values.Count - 1));

        double x = Math.Clamp(anchorX - boxWidth / 2.0, plot.Left + 4, Math.Max(plot.Left + 4, plot.Right - boxWidth - 4));
        double y = plot.Top + 4;

        Color bg = ResolveResourceColor("TuiSurface", isDark ? Color.Parse("#242426") : Colors.White);
        Color border = ResolveResourceColor("TuiBorder", isDark ? Color.Parse("#3A3A3A") : Color.Parse("#D6D6D6"));

        var rect = new Rect(x, y, boxWidth, boxHeight);
        context.DrawRectangle(
            new SolidColorBrush(Color.FromArgb(242, bg.R, bg.G, bg.B)),
            new Pen(new SolidColorBrush(border), 1),
            new RoundedRect(rect, 8));

        context.DrawText(titleFt, new Point(x + 10, y + 6));
        context.DrawText(detailFt, new Point(x + 10, y + 8 + titleFt.Height));
    }

    private Rect GetMainPlotRect()
    {
        const double leftPad = 42;
        const double rightPad = 10;
        const double topPad = 10;
        const double bottomPad = 24;
        return new Rect(
            leftPad,
            topPad,
            Math.Max(0, Bounds.Width - leftPad - rightPad),
            Math.Max(0, Bounds.Height - topPad - bottomPad));
    }

    private static List<Point> BuildSeriesPoints(IReadOnlyList<double> values, Rect plot, double axisMax, bool alignCenters)
    {
        int count = values.Count;
        var points = new List<Point>(count);
        for (int i = 0; i < count; i++)
        {
            double x = count == 1
                ? plot.Left + plot.Width / 2.0
                : alignCenters
                    ? plot.Left + (i + 0.5) * (plot.Width / count)
                    : plot.Left + i * (plot.Width / (count - 1));
            double ratio = axisMax > 0 ? Math.Clamp(Math.Max(0, values[i]) / axisMax, 0, 1) : 0;
            double y = plot.Bottom - plot.Height * ratio;
            points.Add(new Point(x, y));
        }
        return points;
    }

    private static StreamGeometry BuildSmoothLineGeometry(IReadOnlyList<Point> points)
    {
        var geom = new StreamGeometry();
        if (points.Count == 0)
            return geom;

        using StreamGeometryContext ctx = geom.Open();
        ctx.BeginFigure(points[0], isFilled: false);
        if (points.Count == 1)
        {
            ctx.LineTo(points[0]);
            return geom;
        }

        double minY = double.PositiveInfinity;
        double maxY = double.NegativeInfinity;
        for (int i = 0; i < points.Count; i++)
        {
            minY = Math.Min(minY, points[i].Y);
            maxY = Math.Max(maxY, points[i].Y);
        }

        for (int i = 0; i < points.Count - 1; i++)
        {
            Point p0 = i > 0 ? points[i - 1] : points[i];
            Point p1 = points[i];
            Point p2 = points[i + 1];
            Point p3 = i + 2 < points.Count ? points[i + 2] : p2;

            // Catmull-Rom to cubic Bezier with vertical clamping to avoid undershoot below zero baseline
            double cp1x = p1.X + (p2.X - p0.X) / 6.0;
            double cp1y = Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6.0, minY, maxY);
            double cp2x = p2.X - (p3.X - p1.X) / 6.0;
            double cp2y = Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6.0, minY, maxY);

            ctx.CubicBezierTo(new Point(cp1x, cp1y), new Point(cp2x, cp2y), p2);
        }

        return geom;
    }

    private static StreamGeometry BuildSmoothAreaGeometry(IReadOnlyList<Point> points, double baselineY)
    {
        var geom = new StreamGeometry();
        if (points.Count == 0)
            return geom;

        using StreamGeometryContext ctx = geom.Open();
        ctx.BeginFigure(new Point(points[0].X, baselineY), isFilled: true);
        ctx.LineTo(points[0]);

        if (points.Count > 1)
        {
            double minY = double.PositiveInfinity;
            double maxY = double.NegativeInfinity;
            for (int i = 0; i < points.Count; i++)
            {
                minY = Math.Min(minY, points[i].Y);
                maxY = Math.Max(maxY, points[i].Y);
            }

            for (int i = 0; i < points.Count - 1; i++)
            {
                Point p0 = i > 0 ? points[i - 1] : points[i];
                Point p1 = points[i];
                Point p2 = points[i + 1];
                Point p3 = i + 2 < points.Count ? points[i + 2] : p2;

                double cp1x = p1.X + (p2.X - p0.X) / 6.0;
                double cp1y = Math.Clamp(p1.Y + (p2.Y - p0.Y) / 6.0, minY, maxY);
                double cp2x = p2.X - (p3.X - p1.X) / 6.0;
                double cp2y = Math.Clamp(p2.Y - (p3.Y - p1.Y) / 6.0, minY, maxY);

                ctx.CubicBezierTo(new Point(cp1x, cp1y), new Point(cp2x, cp2y), p2);
            }
        }

        ctx.LineTo(new Point(points[^1].X, baselineY));
        ctx.EndFigure(true);
        return geom;
    }

    private (Color Start, Color End, Color Highlight) GetAccentColors(bool isDark)
    {
        return AccentPreset switch
        {
            UsageChartAccent.Indigo => isDark
                ? (Color.Parse("#60A5FA"), Color.Parse("#818CF8"), Color.Parse("#6366F1"))
                : (Color.Parse("#3B82F6"), Color.Parse("#6366F1"), Color.Parse("#4F46E5")),
            UsageChartAccent.Lilac => isDark
                ? (Color.Parse("#C4B5FD"), Color.Parse("#A78BFA"), Color.Parse("#8B5CF6"))
                : (Color.Parse("#A78BFA"), Color.Parse("#8B5CF6"), Color.Parse("#7C3AED")),
            _ => isDark
                ? (Color.Parse("#7CC4FA"), Color.Parse("#C4B5FD"), Color.Parse("#818CF8"))
                : (Color.Parse("#93C5FD"), Color.Parse("#D8B4FE"), Color.Parse("#6366F1"))
        };
    }

    private static double ComputeNiceAxisMax(double rawMax)
    {
        if (rawMax <= 0)
            return 100;

        double padded = rawMax * 1.12;
        double magnitude = Math.Pow(10, Math.Floor(Math.Log10(padded)));
        double normalized = padded / magnitude;
        double niceNorm = normalized switch
        {
            <= 1.2 => 1.2,
            <= 1.5 => 1.5,
            <= 2.0 => 2.0,
            <= 3.0 => 3.0,
            <= 4.5 => 4.5,
            <= 6.0 => 6.0,
            <= 8.0 => 8.0,
            _ => 10.0
        };
        return Math.Max(3.0, niceNorm * magnitude);
    }

    private string FormatAxisTick(double value)
    {
        if (value <= 0)
            return "0";
        if (UnitSuffix == " ms" && value >= 1000)
            return $"{value / 1000.0:0.#}s";
        if (value >= 1_000_000)
            return $"{value / 1_000_000:0.#}M";
        if (value >= 1_000)
            return $"{value / 1_000:0.#}k";
        return Math.Round(value).ToString("0", CultureInfo.InvariantCulture);
    }

    private static Color LerpColor(Color from, Color to, double t)
    {
        double clamped = Math.Clamp(t, 0, 1);
        byte r = (byte)Math.Round(from.R + (to.R - from.R) * clamped);
        byte g = (byte)Math.Round(from.G + (to.G - from.G) * clamped);
        byte b = (byte)Math.Round(from.B + (to.B - from.B) * clamped);
        return Color.FromRgb(r, g, b);
    }

    private static bool ResolveIsDarkTheme()
    {
        return Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
    }

    private static Color ResolveResourceColor(string key, Color fallback)
    {
        if (Application.Current is { } app &&
            app.TryFindResource(key, app.ActualThemeVariant, out object? resource) &&
            resource is ISolidColorBrush solid)
        {
            return solid.Color;
        }
        return fallback;
    }
}
