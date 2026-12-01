using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;

namespace CyberTelemetry.Controls;

// 轻量进度条：一次 OnRender 绘制轨道与渐变填充，数值变化时才重绘。
public sealed class GradientBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(GradientBar),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(GradientBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(GradientBar),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, Math.Round(Math.Clamp(value, 0, 100), 1)); }
    public Brush? Fill { get => (Brush?)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush? Track { get => (Brush?)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public GradientBar() { Height = 7; SnapsToDevicePixels = true; }

    protected override void OnRender(DrawingContext dc)
    {
        var width = ActualWidth; var height = ActualHeight;
        if (width < 2 || height < 1) return;
        var radius = height / 2;
        dc.DrawRoundedRectangle(Track ?? (Brush)FindResource("TrackBrush"), null, new Rect(0, 0, width, height), radius, radius);
        if (Value <= 0 || Fill is null) return;
        var fillWidth = Math.Max(height, width * Value / 100);
        // 渐变按整条长度铺开，填充只露出前段，保持“越满越偏终点色”的观感。
        dc.PushClip(new RectangleGeometry(new Rect(0, 0, fillWidth, height), radius, radius));
        dc.DrawRectangle(Fill, null, new Rect(0, 0, width, height));
        dc.Pop();
    }
}
