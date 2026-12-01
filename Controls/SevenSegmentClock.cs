using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace CyberTelemetry.Controls;

// 七段数码时钟：蓝→紫横向渐变。未点亮段的几何只构建一次；点亮段每秒合并成两个几何组各绘制一次。
public sealed class SevenSegmentClock : FrameworkElement
{
    public static readonly DependencyProperty TimeProperty = DependencyProperty.Register(nameof(Time), typeof(string), typeof(SevenSegmentClock),
        new FrameworkPropertyMetadata("00:00:00", FrameworkPropertyMetadataOptions.AffectsRender));
    private const double DesignWidth = 466, DesignHeight = 112;
    private static readonly string[] DigitSegments = ["abcdef", "bc", "abdeg", "abcdg", "bcfg", "acdfg", "acdefg", "abc", "abcdefg", "abcdfg"];
    private static readonly Geometry[] LargeSegments = CreateSegments(false), SmallSegments = CreateSegments(true);
    private static readonly Brush Active = CreateActive();
    private static readonly Brush Inactive = Frozen(Color.FromArgb(20, 40, 80, 170));
    private static readonly Pen Halo = CreateHalo();
    private static readonly Geometry Ghost = BuildGhost();

    public string Time { get => (string)GetValue(TimeProperty); set => SetValue(TimeProperty, value); }

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 1 || ActualHeight < 1) return;
        var scale = Math.Min(ActualWidth / DesignWidth, ActualHeight / DesignHeight);
        dc.PushTransform(new TranslateTransform(0, (ActualHeight - DesignHeight * scale) / 2));
        dc.PushTransform(new ScaleTransform(scale, scale));
        dc.DrawGeometry(Inactive, null, Ghost);
        var clock = Time.Length == 8 ? Time : "00:00:00";
        var large = new GeometryGroup(); var small = new GeometryGroup();
        Layout(clock, (geometry, isSmall) => (isSmall ? small : large).Children.Add(geometry), litOnly: true);
        dc.DrawGeometry(null, Halo, large);
        dc.DrawGeometry(Active, null, large);
        dc.PushOpacity(.74);
        dc.DrawGeometry(Active, null, small);
        dc.Pop();
        dc.Pop(); dc.Pop();
    }

    // 统一的排版：时分大号，秒小号；数字带 -6° 斜切。
    private static void Layout(string clock, Action<Geometry, bool> add, bool litOnly)
    {
        var x = 10d; var index = 0;
        foreach (var character in clock)
        {
            var small = index >= 4;
            if (character == ':')
            {
                var size = small ? 6d : 9d; var top = small ? 62d : 32d;
                add(new EllipseGeometry(new Rect(x, top, size, size)), small);
                add(new EllipseGeometry(new Rect(x - (small ? 2 : 3.5), top + (small ? 22 : 37), size, size)), small);
                x += small ? 17 : 26;
                continue;
            }
            var digit = character is >= '0' and <= '9' ? character - '0' : 8;
            var transform = new TransformGroup();
            transform.Children.Add(new SkewTransform(-6, 0));
            transform.Children.Add(new TranslateTransform(x + (small ? 4 : 6), small ? 42 : 4));
            transform.Freeze();
            var segments = small ? SmallSegments : LargeSegments;
            for (var i = 0; i < segments.Length; i++)
            {
                if (litOnly && !DigitSegments[digit].Contains((char)('a' + i))) continue;
                add(new GeometryGroup { Children = { segments[i] }, Transform = transform }, small);
            }
            x += small ? 49 : 78;
            index++;
        }
    }

    private static Geometry BuildGhost()
    {
        var group = new GeometryGroup();
        Layout("88:88:88", (geometry, _) => { if (geometry is not EllipseGeometry) group.Children.Add(geometry); }, litOnly: false);
        group.Freeze(); return group;
    }

    private static Geometry[] CreateSegments(bool small)
    {
        var width = small ? 38d : 62d; var height = small ? 66d : 104d;
        var stroke = small ? 7d : 11.5d; var gap = small ? 1.6d : 2.2d;
        var half = stroke / 2; var vertical = (height - stroke) / 2;
        return
        [
            Horizontal(width / 2, half, width - stroke - gap * 2, stroke),
            Vertical(width - half, half + vertical / 2, vertical - gap * 2, stroke),
            Vertical(width - half, height / 2 + vertical / 2, vertical - gap * 2, stroke),
            Horizontal(width / 2, height - half, width - stroke - gap * 2, stroke),
            Vertical(half, height / 2 + vertical / 2, vertical - gap * 2, stroke),
            Vertical(half, half + vertical / 2, vertical - gap * 2, stroke),
            Horizontal(width / 2, height / 2, width - stroke - gap * 2, stroke)
        ];
    }

    private static Geometry Horizontal(double cx, double cy, double length, double t) => Polygon(
        new(cx - length / 2, cy), new(cx - length / 2 + t / 2, cy - t / 2), new(cx + length / 2 - t / 2, cy - t / 2),
        new(cx + length / 2, cy), new(cx + length / 2 - t / 2, cy + t / 2), new(cx - length / 2 + t / 2, cy + t / 2));

    private static Geometry Vertical(double cx, double cy, double length, double t) => Polygon(
        new(cx, cy - length / 2), new(cx + t / 2, cy - length / 2 + t / 2), new(cx + t / 2, cy + length / 2 - t / 2),
        new(cx, cy + length / 2), new(cx - t / 2, cy + length / 2 - t / 2), new(cx - t / 2, cy - length / 2 + t / 2));

    private static Geometry Polygon(params Point[] points)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], true, true);
            context.PolyLineTo(points.Skip(1).ToArray(), true, false);
        }
        geometry.Freeze(); return geometry;
    }

    private static Brush CreateActive()
    {
        var brush = new LinearGradientBrush { MappingMode = BrushMappingMode.Absolute, StartPoint = new Point(0, 0), EndPoint = new Point(DesignWidth - 20, 0) };
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x1F, 0x4F, 0xE0), 0));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x4B, 0x3F, 0xE0), .55));
        brush.GradientStops.Add(new GradientStop(Color.FromRgb(0x9B, 0x3F, 0xD0), 1));
        brush.Freeze(); return brush;
    }

    private static Pen CreateHalo()
    {
        var pen = new Pen(Frozen(Color.FromArgb(34, 58, 79, 208)), 4) { LineJoin = PenLineJoin.Round };
        pen.Freeze(); return pen;
    }

    private static Brush Frozen(Color color) { var brush = new SolidColorBrush(color); brush.Freeze(); return brush; }
}
