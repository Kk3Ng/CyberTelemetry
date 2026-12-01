using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using CyberTelemetry.Configuration;
using CyberTelemetry.Models;
using CyberTelemetry.Services;
using Brush = System.Windows.Media.Brush;
using FontFamily = System.Windows.Media.FontFamily;

namespace CyberTelemetry.Controls;

// 单个额度来源：外圈较长窗口（周，青→蓝），内圈较短窗口（5h，橙→玫红）。
public sealed class QuotaProviderControl : Grid
{
    private readonly ArcGauge _weekly, _session;
    private readonly Run _name, _origin;
    private readonly TextBlock _weeklyLabel, _sessionLabel, _weeklyValue, _sessionValue, _weeklyReset, _sessionReset;
    private readonly Brush _sessionTextBrush, _mutedValueBrush;
    private QuotaSourceSnapshot? _snapshot;
    public string SourceId { get; }

    public QuotaProviderControl(QuotaSourceSettings settings)
    {
        SourceId = settings.Id;
        var primary = (Brush)FindResource("PrimaryTextBrush");
        var tertiary = (Brush)FindResource("TertiaryTextBrush");
        var weeklyText = (Brush)FindResource("WeeklyTextBrush");
        _sessionTextBrush = (Brush)FindResource("SessionTextBrush");
        _mutedValueBrush = tertiary;
        var track = (Brush)FindResource("TrackBrush");
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) });
        RowDefinitions.Add(new RowDefinition());
        var heading = Text("", 16, primary);
        heading.FontWeight = FontWeights.Bold;
        heading.TextTrimming = TextTrimming.CharacterEllipsis;
        _name = new Run();
        _origin = new Run { FontSize = 12, FontWeight = FontWeights.Medium, Foreground = tertiary };
        heading.Inlines.Add(_name);
        heading.Inlines.Add(_origin);
        Children.Add(heading);
        var content = new Grid();
        SetRow(content, 1); Children.Add(content);
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(11) });
        content.ColumnDefinitions.Add(new ColumnDefinition());
        var rings = new Grid { Width = 78, Height = 78, VerticalAlignment = VerticalAlignment.Center };
        _weekly = new ArcGauge { Width = 78, Height = 78, StrokeThickness = 8, Accent = (Brush)FindResource("WeeklyGradient"), Track = track };
        _session = new ArcGauge { Width = 50, Height = 50, StrokeThickness = 7, Accent = (Brush)FindResource("SessionGradient"), Track = track };
        rings.Children.Add(_weekly); rings.Children.Add(_session); content.Children.Add(rings);
        var metrics = new Grid { VerticalAlignment = VerticalAlignment.Center }; SetColumn(metrics, 2); content.Children.Add(metrics);
        metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); metrics.RowDefinitions.Add(new RowDefinition { Height = new GridLength(4) }); metrics.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        (_weeklyLabel, _weeklyValue, _weeklyReset) = AddMetric(metrics, 0, settings.WeeklyLabel, weeklyText, tertiary);
        (_sessionLabel, _sessionValue, _sessionReset) = AddMetric(metrics, 2, settings.SessionLabel, _sessionTextBrush, tertiary);
        Update(null, settings);
    }

    private (TextBlock, TextBlock, TextBlock) AddMetric(Grid parent, int row, string label, Brush accent, Brush muted)
    {
        var grid = new Grid();
        SetRow(grid, row); parent.Children.Add(grid);
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(21) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(17) });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var labelText = Text(label, 13, accent); labelText.FontWeight = FontWeights.Bold; labelText.VerticalAlignment = VerticalAlignment.Bottom; labelText.TextTrimming = TextTrimming.CharacterEllipsis;
        var value = Text("—", 19, accent); value.FontWeight = FontWeights.Bold; value.FontFamily = (FontFamily)FindResource("NumberFont"); value.VerticalAlignment = VerticalAlignment.Bottom; SetColumn(value, 1);
        var reset = Text("未读取", 12, muted); SetRow(reset, 1); SetColumnSpan(reset, 2); reset.TextTrimming = TextTrimming.CharacterEllipsis; reset.VerticalAlignment = VerticalAlignment.Bottom;
        grid.Children.Add(labelText); grid.Children.Add(value); grid.Children.Add(reset);
        return (labelText, value, reset);
    }
    public void Update(QuotaSourceSnapshot? snapshot, QuotaSourceSettings settings)
    {
        _snapshot = snapshot;
        _name.Text = settings.Name;
        _origin.Text = string.IsNullOrWhiteSpace(settings.Origin) ? "" : $" {settings.Origin}";
        _weeklyLabel.Text = snapshot?.Weekly.Label ?? settings.WeeklyLabel;
        _sessionLabel.Text = snapshot?.Session.Label ?? settings.SessionLabel;
        _weekly.Value = snapshot?.Weekly.RemainingPercent ?? 0;
        _session.Value = snapshot?.Session.RemainingPercent ?? 0;
        _weekly.Opacity = snapshot?.Weekly.RemainingPercent is null ? .55 : 1;
        _session.Opacity = snapshot?.Session.RemainingPercent is null ? .55 : 1;
        _weeklyValue.Text = FormatValue(snapshot?.Weekly.RemainingPercent);
        _sessionValue.Text = FormatValue(snapshot?.Session.RemainingPercent);
        _weeklyValue.Foreground = snapshot?.Weekly.RemainingPercent is null ? _mutedValueBrush : _weeklyLabel.Foreground;
        _sessionValue.Foreground = snapshot?.Session.RemainingPercent is null ? _mutedValueBrush : _sessionTextBrush;
        RefreshCountdowns();
        ToolTip = snapshot is null ? "等待额度来源" : string.Join("\n",
            new[] { snapshot.Status, Describe(snapshot.Weekly), Describe(snapshot.Session) }.OfType<string>());
    }

    public void RefreshCountdowns()
    {
        _weeklyReset.Text = FormatReset(_snapshot?.Weekly, _snapshot?.Status);
        _sessionReset.Text = FormatReset(_snapshot?.Session, _snapshot?.Status);
    }

    private string FormatValue(double? value)
    {
        if (value is null) return "—";
        if (value is > 99.9 and < 100) return ">99.9%";
        if (value is > 0 and < .1) return "<0.1%";
        return $"{value:0.#}%";
    }

    private static string? Describe(QuotaMetric metric)
    {
        if (metric.RemainingPercent is not { } value) return null;
        var reset = metric.ResetsAt is { } time ? $" · {time.ToLocalTime():MM/dd HH:mm} 重置" : "";
        return $"{metric.Label} 剩余 {value:0.####}%{reset}";
    }

    private string FormatReset(QuotaMetric? metric, string? status)
    {
        if (metric?.RemainingPercent is null) return status ?? "等待读取";
        var prefix = status?.Contains("缓存", StringComparison.Ordinal) == true ? "缓存 · " : "";
        if (metric.ResetsAt is null) return prefix + (metric.RemainingPercent == 100 ? "额度已满" : "未提供重置时间");
        var delta = metric.ResetsAt.Value - DateTimeOffset.Now;
        if (delta <= TimeSpan.Zero) return prefix + "等待刷新";
        var remaining = delta.TotalDays >= 1 ? $"{(int)delta.TotalDays}天 {delta.Hours}时" : delta.TotalHours >= 1 ? $"{(int)delta.TotalHours}时 {delta.Minutes}分" : $"{Math.Max(1, (int)delta.TotalMinutes)}分";
        return prefix + remaining + "后重置";
    }

    private static TextBlock Text(string text, double size, Brush brush) => new() { Text = text, FontSize = size, Foreground = brush };
}
