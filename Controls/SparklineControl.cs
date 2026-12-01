using System.Windows;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;

namespace CyberTelemetry.Controls;

public sealed class SparklineControl : FrameworkElement
{
    private static readonly Pen GridPen = CreateGridPen();
    private IReadOnlyList<double> _values = Array.Empty<double>();

    public Brush Stroke { get; set; } = Brushes.Cyan;
    public double Maximum { get; set; }

    public void SetValues(IReadOnlyList<double> values)
    {
        _values = values;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);

        for (var i = 1; i < 4; i++)
        {
            var y = ActualHeight * i / 4;
            drawingContext.DrawLine(GridPen, new Point(0, y), new Point(ActualWidth, y));
        }

        if (_values.Count < 2 || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var max = Maximum > 0 ? Maximum : Math.Max(1, _values.Max() * 1.12);
        var step = ActualWidth / (_values.Count - 1);
        var geometry = new StreamGeometry();

        using (var context = geometry.Open())
        {
            for (var i = 0; i < _values.Count; i++)
            {
                var x = i * step;
                var normalized = Math.Clamp(_values[i] / max, 0, 1);
                var y = ActualHeight - normalized * (ActualHeight - 4) - 2;

                if (i == 0)
                {
                    context.BeginFigure(new Point(x, y), false, false);
                }
                else
                {
                    context.LineTo(new Point(x, y), true, false);
                }
            }
        }

        geometry.Freeze();
        var linePen = new Pen(Stroke, 2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        drawingContext.DrawGeometry(null, linePen, geometry);

        var last = _values[^1];
        var lastY = ActualHeight - Math.Clamp(last / max, 0, 1) * (ActualHeight - 4) - 2;
        drawingContext.DrawEllipse(Stroke, null, new Point(ActualWidth - 2, lastY), 2.5, 2.5);
    }

    private static Pen CreateGridPen()
    {
        var brush = new SolidColorBrush(Color.FromArgb(65, 80, 107, 122));
        brush.Freeze();
        var pen = new Pen(brush, 1);
        pen.Freeze();
        return pen;
    }
}
