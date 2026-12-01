using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace CyberTelemetry.Controls;

public enum WeatherKind { Sunny, Cloudy, Overcast, Rain, Snow, Fog, Thunder }

// 矢量彩色天气图标：只在天气变化（约 10 分钟）时重绘。
public sealed class WeatherIcon : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(WeatherKind), typeof(WeatherIcon),
        new FrameworkPropertyMetadata(WeatherKind.Sunny, FrameworkPropertyMetadataOptions.AffectsRender));
    public WeatherKind Kind { get => (WeatherKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }

    private static readonly Brush SunFill = Frozen(Color.FromRgb(0xFF, 0xC2, 0x3D));
    private static readonly Pen SunRay = FrozenPen(Color.FromRgb(0xF5, 0x9E, 0x0B), 2.4);
    private static readonly Brush CloudFill = FrozenGradient(Color.FromRgb(0xFF, 0xFF, 0xFF), Color.FromRgb(0xC9, 0xD8, 0xF0));
    private static readonly Brush DarkCloudFill = FrozenGradient(Color.FromRgb(0xC7, 0xD1, 0xE2), Color.FromRgb(0x8C, 0x9B, 0xB6));
    private static readonly Pen CloudEdge = FrozenPen(Color.FromRgb(0x7D, 0x93, 0xBA), 1.4);
    private static readonly Pen RainPen = FrozenPen(Color.FromRgb(0x2F, 0x7B, 0xF0), 2.2);
    private static readonly Pen SnowPen = FrozenPen(Color.FromRgb(0x4F, 0xA8, 0xFF), 1.8);
    private static readonly Pen FogPen = FrozenPen(Color.FromRgb(0x8D, 0x9B, 0xB4), 2.4);
    private static readonly Brush BoltFill = Frozen(Color.FromRgb(0xFF, 0xB5, 0x47));

    public static WeatherKind FromCondition(string condition) =>
        condition.Contains('雷') ? WeatherKind.Thunder :
        condition.Contains('雨') ? WeatherKind.Rain :
        condition.Contains('雪') ? WeatherKind.Snow :
        condition.Contains('雾') || condition.Contains('霾') || condition.Contains('沙') || condition.Contains('尘') ? WeatherKind.Fog :
        condition.Contains('阴') ? WeatherKind.Overcast :
        condition.Contains('云') ? WeatherKind.Cloudy : WeatherKind.Sunny;

    protected override void OnRender(DrawingContext dc)
    {
        var s = Math.Min(ActualWidth, ActualHeight) / 34;
        if (s <= 0) return;
        dc.PushTransform(new ScaleTransform(s, s));
        switch (Kind)
        {
            case WeatherKind.Sunny: Sun(dc, 17, 17, 6.5, 1); break;
            case WeatherKind.Cloudy: Sun(dc, 12, 12, 5, .8); Cloud(dc, 4, 13, CloudFill); break;
            case WeatherKind.Overcast: Cloud(dc, 1, 6, DarkCloudFill); Cloud(dc, 4, 11, CloudFill); break;
            case WeatherKind.Rain: Cloud(dc, 2, 5, CloudFill); Drops(dc); break;
            case WeatherKind.Snow: Cloud(dc, 2, 5, CloudFill); Flakes(dc); break;
            case WeatherKind.Fog: Cloud(dc, 2, 4, CloudFill); for (var i = 0; i < 3; i++) dc.DrawLine(FogPen, new Point(6 + i * 2, 25 + i * 4), new Point(28 - i * 2, 25 + i * 4)); break;
            case WeatherKind.Thunder: Cloud(dc, 2, 4, DarkCloudFill); Bolt(dc); break;
        }
        dc.Pop();
    }

    private static void Sun(DrawingContext dc, double cx, double cy, double r, double scale)
    {
        for (var i = 0; i < 8; i++)
        {
            var a = i * Math.PI / 4; var inner = r + 3.5 * scale; var outer = r + 7 * scale;
            dc.DrawLine(SunRay, new Point(cx + Math.Cos(a) * inner, cy + Math.Sin(a) * inner), new Point(cx + Math.Cos(a) * outer, cy + Math.Sin(a) * outer));
        }
        dc.DrawEllipse(SunFill, null, new Point(cx, cy), r, r);
    }

    private static void Cloud(DrawingContext dc, double x, double y, Brush fill)
    {
        var g = new GeometryGroup { FillRule = FillRule.Nonzero };
        g.Children.Add(new EllipseGeometry(new Point(x + 9, y + 11), 6, 6));
        g.Children.Add(new EllipseGeometry(new Point(x + 16, y + 8), 7.5, 7.5));
        g.Children.Add(new EllipseGeometry(new Point(x + 22.5, y + 12), 5.5, 5.5));
        g.Children.Add(new RectangleGeometry(new Rect(x + 9, y + 11, 13.5, 6.5), 0, 0));
        var outline = g.GetFlattenedPathGeometry().GetOutlinedPathGeometry();
        dc.DrawGeometry(fill, CloudEdge, outline);
    }

    private static void Drops(DrawingContext dc)
    {
        foreach (var x in new[] { 10d, 17, 24 }) dc.DrawLine(RainPen, new Point(x, 25), new Point(x - 2.5, 31));
    }

    private static void Flakes(DrawingContext dc)
    {
        foreach (var x in new[] { 10d, 17, 24 })
            for (var i = 0; i < 3; i++)
            {
                var a = i * Math.PI / 3;
                dc.DrawLine(SnowPen, new Point(x - Math.Cos(a) * 3, 28 - Math.Sin(a) * 3), new Point(x + Math.Cos(a) * 3, 28 + Math.Sin(a) * 3));
            }
    }

    private static void Bolt(DrawingContext dc)
    {
        var bolt = Geometry.Parse("M 18,21 L 12,29 L 16.5,29 L 14,34 L 22,25 L 17.5,25 L 20,21 Z"); bolt.Freeze();
        dc.DrawGeometry(BoltFill, null, bolt);
    }

    private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
    private static Brush FrozenGradient(Color a, Color b) { var g = new LinearGradientBrush(a, b, 90); g.Freeze(); return g; }
    private static Pen FrozenPen(Color c, double w) { var p = new Pen(Frozen(c), w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }; p.Freeze(); return p; }
}
