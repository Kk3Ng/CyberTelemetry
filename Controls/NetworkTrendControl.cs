using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using Size = System.Windows.Size;

namespace CyberTelemetry.Controls;

// 紧凑双轴网速图。曲线只在新采样到达或量程变化时重建；
// 两次采样之间的平滑滚动只修改一个 TranslateTransform，由合成层平移已有的曲线，不重新生成几何。
public sealed class NetworkTrendControl : FrameworkElement
{
    public const int MaximumPoints = 60;
    public const double ScaleRiseSeconds = .8, ScaleFallSeconds = 2.5;
    public const double TopPadding = 18, BottomPadding = 18;
    private readonly List<Sample> _samples = [];
    private readonly ContainerVisual _host = new();
    private readonly DrawingVisual _curve = new();
    private readonly TranslateTransform _shift = new();
    private DateTimeOffset _now = DateTimeOffset.Now, _lastFrame, _anchor;
    private double _downloadRange = 2, _uploadRange = 2, _drawnDownloadRange, _drawnUploadRange;
    private bool _dirty = true;
    private Size _drawnSize;
    private static readonly Pen GridPen = CreatePen(Color.FromArgb(26, 30, 60, 120), .9, true);
    private static readonly Pen BasePen = CreatePen(Color.FromArgb(46, 30, 60, 120), 1, false);
    public Brush DownloadBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0x2F, 0x62, 0xF0));
    public Brush UploadBrush { get; set; } = new SolidColorBrush(Color.FromRgb(0xE0, 0x40, 0x8F));
    public double DownloadScale => _downloadRange;
    public double UploadScale => _uploadRange;
    public int SampleCount => _samples.Count;
    public int CurveRebuilds { get; private set; }

    public NetworkTrendControl()
    {
        _curve.Transform = _shift;
        _host.Children.Add(_curve);
        AddVisualChild(_host);
        SizeChanged += (_, _) => { _dirty = true; InvalidateVisual(); };
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => _host;

    public void AddSample(DateTimeOffset time, double download, double upload)
    {
        _samples.Add(new(time, Math.Max(0, download), Math.Max(0, upload)));
        while (_samples.Count > MaximumPoints) _samples.RemoveAt(0);
        if (_samples.Count == 1) { _downloadRange = TargetRange(true); _uploadRange = TargetRange(false); }
        _dirty = true;
    }

    public void SetValues(IReadOnlyList<double> download, IReadOnlyList<double> upload)
    {
        _samples.Clear();
        _now = DateTimeOffset.Now;
        var count = Math.Min(download.Count, upload.Count);
        for (var i = 0; i < count; i++) AddSample(_now.AddSeconds(i - count + 1), download[i], upload[i]);
        _downloadRange = TargetRange(true); _uploadRange = TargetRange(false);
        Redraw(_now);
    }

    public void Advance(DateTimeOffset now)
    {
        var elapsed = _lastFrame == default ? .05 : Math.Clamp((now - _lastFrame).TotalSeconds, 0, .2);
        _lastFrame = now; _now = now;
        var before = _samples.Count;
        while (_samples.Count > 0 && now - _samples[0].Time > TimeSpan.FromSeconds(60)) _samples.RemoveAt(0);
        if (_samples.Count != before) _dirty = true;
        _downloadRange = Approach(_downloadRange, TargetRange(true), elapsed);
        _uploadRange = Approach(_uploadRange, TargetRange(false), elapsed);
        var rangeMoved = Math.Abs(_downloadRange - _drawnDownloadRange) > _drawnDownloadRange * .015 || Math.Abs(_uploadRange - _drawnUploadRange) > _drawnUploadRange * .015;
        if (_dirty || rangeMoved || _drawnSize != RenderSize) Redraw(now);
        else _shift.X = -Math.Max(0, (now - _anchor).TotalSeconds) * PixelsPerSecond;
    }

    private double PixelsPerSecond => Math.Max(1, ActualWidth) / 60;

    private double TargetRange(bool download)
    {
        var peak = _samples.Count == 0 ? 0 : _samples.Max(s => download ? s.Download : s.Upload);
        return Math.Max(2, peak * 1.16);
    }

    private static double Approach(double current, double target, double elapsed) =>
        current + (target - current) * (1 - Math.Exp(-elapsed / (target > current ? ScaleRiseSeconds : ScaleFallSeconds)));

    protected override void OnRender(DrawingContext dc)
    {
        if (ActualWidth < 40 || ActualHeight < 40) return;
        var area = Area;
        dc.DrawLine(GridPen, new Point(area.Left + 34, area.Top), new Point(area.Right - 34, area.Top));
        dc.DrawLine(GridPen, new Point(area.Left, area.Top + area.Height / 2), new Point(area.Right, area.Top + area.Height / 2));
        dc.DrawLine(BasePen, new Point(area.Left, area.Bottom), new Point(area.Right, area.Bottom));
        _host.Clip = new RectangleGeometry(new Rect(area.Left, 0, area.Width, area.Bottom + 1));
        if (_drawnSize != RenderSize) Redraw(_now);
    }

    private Rect Area => new(0, TopPadding, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight - TopPadding - BottomPadding));

    private void Redraw(DateTimeOffset now)
    {
        _anchor = now; _shift.X = 0; _dirty = false;
        _drawnDownloadRange = _downloadRange; _drawnUploadRange = _uploadRange; _drawnSize = RenderSize;
        CurveRebuilds++;
        using var dc = _curve.RenderOpen();
        if (ActualWidth < 40 || ActualHeight < 40 || _samples.Count < 2) return;
        var area = Area;
        DrawSeries(dc, area, false, _uploadRange, UploadBrush, 1.8);
        DrawSeries(dc, area, true, _downloadRange, DownloadBrush, 2.1);
        var last = _samples[^1];
        var lastPoint = Project(area, last, true, _downloadRange);
        dc.DrawEllipse(DownloadBrush, null, lastPoint, 3, 3);
    }

    private Point Project(Rect area, Sample s, bool download, double range) => new(
        area.Right - Math.Max(0, (_anchor - s.Time).TotalSeconds) * PixelsPerSecond,
        area.Bottom - Math.Clamp((download ? s.Download : s.Upload) / range, 0, 1) * area.Height);

    private void DrawSeries(DrawingContext dc, Rect area, bool download, double range, Brush brush, double thickness)
    {
        var points = _samples.Select(s => Project(area, s, download, range)).ToArray();
        // 单调三次插值保留每个采样点，不产生负值或过冲；不改变真实峰值。
        var slopes = Slopes(points);
        var line = BuildCurve(points, slopes, area.Bottom, false);
        var fill = BuildCurve(points, slopes, area.Bottom, true);
        var color = brush is SolidColorBrush solid ? solid.Color : Color.FromRgb(0x2F, 0x62, 0xF0);
        var tint = new LinearGradientBrush(Color.FromArgb(58, color.R, color.G, color.B), Color.FromArgb(0, color.R, color.G, color.B), 90);
        tint.Freeze();
        dc.DrawGeometry(tint, null, fill);
        var pen = new Pen(brush, thickness) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        pen.Freeze();
        dc.DrawGeometry(null, pen, line);
    }

    private static double[] Slopes(Point[] points)
    {
        var slopes = new double[points.Length];
        var delta = new double[points.Length - 1];
        for (var i = 0; i < delta.Length; i++)
        {
            var width = points[i + 1].X - points[i].X;
            delta[i] = width > .001 ? (points[i + 1].Y - points[i].Y) / width : 0;
        }
        slopes[0] = delta[0]; slopes[^1] = delta[^1];
        for (var i = 1; i < slopes.Length - 1; i++) slopes[i] = delta[i - 1] * delta[i] <= 0 ? 0 : 2 / (1 / delta[i - 1] + 1 / delta[i]);
        for (var i = 0; i < delta.Length; i++)
        {
            if (Math.Abs(delta[i]) < 1e-8) { slopes[i] = slopes[i + 1] = 0; continue; }
            var a = slopes[i] / delta[i]; var b = slopes[i + 1] / delta[i]; var length = a * a + b * b;
            if (length > 9) { var factor = 3 / Math.Sqrt(length); slopes[i] = factor * a * delta[i]; slopes[i + 1] = factor * b * delta[i]; }
        }
        return slopes;
    }

    private static Geometry BuildCurve(Point[] points, double[] slopes, double bottom, bool fill)
    {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], fill, fill);
            for (var i = 0; i < points.Length - 1; i++)
            {
                var step = Math.Max(0, points[i + 1].X - points[i].X) / 3;
                context.BezierTo(new Point(points[i].X + step, points[i].Y + slopes[i] * step),
                    new Point(points[i + 1].X - step, points[i + 1].Y - slopes[i + 1] * step), points[i + 1], true, false);
            }
            if (fill) { context.LineTo(new Point(points[^1].X, bottom), true, false); context.LineTo(new Point(points[0].X, bottom), true, false); }
        }
        geometry.Freeze(); return geometry;
    }

    public static string AxisLabel(double kilobytesPerSecond) => kilobytesPerSecond >= 1024
        ? (kilobytesPerSecond / 1024).ToString(kilobytesPerSecond >= 10240 ? "0" : "0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB/s"
        : kilobytesPerSecond.ToString(kilobytesPerSecond < 10 ? "0.0" : "0", System.Globalization.CultureInfo.InvariantCulture) + " KB/s";

    private static Pen CreatePen(Color color, double width, bool dashed)
    {
        var pen = new Pen(new SolidColorBrush(color), width);
        if (dashed) pen.DashStyle = new DashStyle([2d, 4d], 0);
        pen.Freeze(); return pen;
    }

    private sealed record Sample(DateTimeOffset Time, double Download, double Upload);
}
