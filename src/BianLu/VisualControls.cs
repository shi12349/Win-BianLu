using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;

namespace BianLu;

public enum IconKind
{
    Crop,
    Monitor,
    Video,
    MonitorRecord,
    Tune,
    Power,
    Pause,
    Play,
    Stop,
    Close,
    Folder,
    Check,
    Camera,
    External,
}

/// <summary>Crisp vector line icons drawn on a 24x24 grid, scalable to any size.</summary>
public sealed class IconGlyph : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(IconKind), typeof(IconGlyph),
        new FrameworkPropertyMetadata(IconKind.Crop, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(IconGlyph),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(
        nameof(StrokeThickness), typeof(double), typeof(IconGlyph),
        new FrameworkPropertyMetadata(1.8, FrameworkPropertyMetadataOptions.AffectsRender));

    public IconKind Kind { get => (IconKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    private static readonly Dictionary<IconKind, Geometry> Geometries = BuildGeometries();

    private static Geometry G(string data) => Geometry.Parse(data).GetAsFrozen() as Geometry ?? Geometry.Parse(data);

    private static Dictionary<IconKind, Geometry> BuildGeometries()
    {
        return new Dictionary<IconKind, Geometry>
        {
            [IconKind.Crop] = G("M6 2 V18 H22 M2 6 H18 V22"),
            [IconKind.Monitor] = G("M3 4 H21 V17 H3 Z M8 21 H16 M12 17 V21"),
            [IconKind.MonitorRecord] = G("M3 4 H21 V17 H3 Z M8 21 H16 M12 17 V21"),
            [IconKind.Video] = G("M3 6.5 H14.5 V17.5 H3 Z M14.5 10 L21 7 V17 L14.5 14"),
            [IconKind.Tune] = G("M4 21 V14 M4 10 V3 M12 21 V12 M12 8 V3 M20 21 V16 M20 12 V3 M1 14 H7 M9 8 H15 M17 16 H23"),
            [IconKind.Power] = G("M12 2.5 V12 M18.4 6.62 A9 9 0 1 1 5.6 6.62"),
            [IconKind.Pause] = G("M8 5.5 V18.5 M16 5.5 V18.5"),
            [IconKind.Close] = G("M6 6 L18 18 M18 6 L6 18"),
            [IconKind.Folder] = G("M3 7 H9.2 L11.2 9.2 H21 V19 H3 Z"),
            [IconKind.Check] = G("M4 12.5 L9 17.5 L20 6.5"),
            [IconKind.Camera] = G("M3 7.5 H7 L9 4.5 H15 L17 7.5 H21 V19 H3 Z M12 9.2 A3.8 3.8 0 1 0 12.01 9.2 Z"),
            [IconKind.External] = G("M14 4 H20 V10 M20 4 L11 13 M10 6 H5 V19 H18 V14"),
        };
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0 || double.IsNaN(w) || double.IsNaN(h)) return;
        double size = Math.Min(w, h);
        double scale = size / 24.0;
        dc.PushTransform(new TranslateTransform((w - size) / 2.0, (h - size) / 2.0));
        dc.PushTransform(new ScaleTransform(scale, scale));

        var brush = Foreground ?? Brushes.White;
        var pen = new Pen(brush, Math.Max(0.5, StrokeThickness) / scale)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        switch (Kind)
        {
            case IconKind.Play:
                dc.DrawGeometry(brush, null, G("M7.8 5 L19 12 L7.8 19 Z"));
                break;
            case IconKind.Stop:
                dc.DrawRoundedRectangle(brush, null, new Rect(5.5, 5.5, 13, 13), 2.8, 2.8);
                break;
            case IconKind.MonitorRecord:
                if (Geometries.TryGetValue(Kind, out var mon)) dc.DrawGeometry(null, pen, mon);
                dc.DrawEllipse(brush, null, new Point(12, 10.5), 3.05, 3.05);
                break;
            default:
                if (Geometries.TryGetValue(Kind, out var geometry)) dc.DrawGeometry(null, pen, geometry);
                break;
        }
        dc.Pop();
        dc.Pop();
    }
}

/// <summary>The BianLu brand mark: four crop brackets around a central record dot.</summary>
public sealed class BrandMark : FrameworkElement
{
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(BrandMark),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    private static readonly Geometry Brackets = Geometry.Parse("M15 8 H6 V17 M25 8 H34 V17 M6 23 V32 H15 M34 23 V32 H25");

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double size = Math.Min(w, h), scale = size / 40.0;
        dc.PushTransform(new TranslateTransform((w - size) / 2.0, (h - size) / 2.0));
        dc.PushTransform(new ScaleTransform(scale, scale));
        var brush = Foreground ?? Brushes.White;
        var pen = new Pen(brush, 2.8 / scale)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        dc.DrawGeometry(null, pen, Brackets);
        dc.DrawEllipse(brush, null, new Point(20, 20), 5.6, 5.6);
        dc.Pop();
        dc.Pop();
    }
}

/// <summary>Countdown progress ring (1 = full circle, 0 = empty), drawn clockwise from the top.</summary>
public sealed class RingProgress : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(RingProgress),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty RingBrushProperty = DependencyProperty.Register(
        nameof(RingBrush), typeof(Brush), typeof(RingProgress),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackBrushProperty = DependencyProperty.Register(
        nameof(TrackBrush), typeof(Brush), typeof(RingProgress),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(32, 255, 255, 255)), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(
        nameof(Thickness), typeof(double), typeof(RingProgress),
        new FrameworkPropertyMetadata(6.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush RingBrush { get => (Brush)GetValue(RingBrushProperty); set => SetValue(RingBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double t = Thickness, radius = Math.Min(w, h) / 2.0 - t / 2.0;
        if (radius <= 0) return;
        var center = new Point(w / 2.0, h / 2.0);
        var trackPen = new Pen(TrackBrush, t);
        dc.DrawEllipse(null, trackPen, center, radius, radius);
        double v = Math.Clamp(Value, 0.0, 1.0);
        if (v <= 0.0001) return;
        if (v >= 0.9999)
        {
            dc.DrawEllipse(null, new Pen(RingBrush, t), center, radius, radius);
            return;
        }
        Point start = PointOnCircle(center, radius, -90);
        Point end = PointOnCircle(center, radius, -90 + 360 * v);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, v > 0.5, SweepDirection.Clockwise, true, false);
        }
        geo.Freeze();
        var pen = new Pen(RingBrush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        dc.DrawGeometry(null, pen, geo);
    }

    private static Point PointOnCircle(Point c, double r, double degrees)
    {
        double rad = degrees * Math.PI / 180.0;
        return new Point(c.X + r * Math.Cos(rad), c.Y + r * Math.Sin(rad));
    }
}
