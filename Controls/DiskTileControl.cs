using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CyberTelemetry.Models;
using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;

namespace CyberTelemetry.Controls;

// 横向进度条磁盘卡：盘符 + 类别 + 使用率，长度直观比较；≥90% 红橙警告，离线半透明显示未知。
public sealed class DiskTileControl : Border
{
    private static readonly string SystemDrive = (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\")[..1];
    private readonly TextBlock _drive, _name, _percent, _capacity;
    private readonly GradientBar _bar;

    public DiskTileControl()
    {
        CornerRadius = new CornerRadius(16); BorderThickness = new Thickness(1);
        Background = FindBrush("TileBrush"); BorderBrush = FindBrush("TileEdgeBrush");
        var layout = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; Child = layout;
        var top = new DockPanel { LastChildFill = true };
        _percent = Text(16, "PrimaryTextBrush", true); DockPanel.SetDock(_percent, Dock.Right);
        _drive = Text(20, "PrimaryTextBrush", true);
        _name = Text(12.5, "SecondaryTextBrush", false); _name.FontFamily = (System.Windows.Media.FontFamily)FindResource("NumberFont");
        _name.Margin = new Thickness(6, 0, 6, 0); _name.VerticalAlignment = VerticalAlignment.Bottom; _name.Padding = new Thickness(0, 0, 0, 2);
        top.Children.Add(_percent); top.Children.Add(_drive); top.Children.Add(_name);
        _percent.VerticalAlignment = VerticalAlignment.Bottom; _percent.Padding = new Thickness(0, 0, 0, 1);
        _bar = new GradientBar { Fill = FindBrush("DiskGradient") };
        _capacity = Text(12.5, "SecondaryTextBrush", false); _capacity.FontWeight = FontWeights.Medium;
        layout.Children.Add(top); layout.Children.Add(_bar); layout.Children.Add(_capacity);
        SetCompact(false);
    }

    public void SetCompact(bool compact)
    {
        Padding = compact ? new Thickness(11, 7, 11, 7) : new Thickness(13, 10, 13, 10);
        _drive.FontSize = compact ? 17 : 20;
        _percent.FontSize = compact ? 14.5 : 16;
        _bar.Margin = compact ? new Thickness(0, 6, 0, 5) : new Thickness(0, 9, 0, 7);
    }

    public void Update(DiskSnapshot disk, bool aggregate = false, int volumeCount = 0)
    {
        var warning = disk.IsOnline && disk.UsedPercent >= 90 && !aggregate;
        _drive.Text = aggregate ? "汇总" : disk.Drive + ":";
        _drive.FontFamily = aggregate ? new System.Windows.Media.FontFamily("Microsoft YaHei UI") : (System.Windows.Media.FontFamily)FindResource("NumberFont");
        _name.Text = aggregate ? $"{volumeCount} 卷" : disk.Kind == "NAS" ? "NAS" : disk.Kind.Contains("移动") ? "USB" :
            string.Equals(disk.Drive, SystemDrive, StringComparison.OrdinalIgnoreCase) ? "系统" : "本地";
        _percent.Text = disk.IsOnline ? $"{disk.UsedPercent:0}%" : "—";
        _percent.Foreground = FindBrush(warning ? "WarnTextBrush" : "PrimaryTextBrush");
        _bar.Value = disk.IsOnline ? disk.UsedPercent : 0;
        _bar.Fill = FindBrush(aggregate ? "RainbowGradient" : warning ? "WarnGradient" : "DiskGradient");
        _capacity.Text = disk.IsOnline ? CompactCapacity(disk.UsedGb, disk.TotalGb) : (string.IsNullOrWhiteSpace(disk.Status) ? "离线 · 未知" : disk.Status);
        Opacity = disk.IsOnline ? 1 : .6;
        Background = aggregate ? AggregateBrush : FindBrush("TileBrush");
        ToolTip = disk.IsOnline ? $"{(aggregate ? "当前显示卷的容量汇总（非真实存储池）" : disk.Drive + ":")}\n已用 {disk.UsedGb:0.00} GB / {disk.TotalGb:0.00} GB\n剩余 {disk.TotalGb - disk.UsedGb:0.00} GB" : "该卷当前未挂载或暂时无法读取，不影响其他指标";
    }

    private static readonly Brush AggregateBrush = CreateAggregateBrush();
    private static Brush CreateAggregateBrush()
    {
        var brush = new LinearGradientBrush(Color.FromArgb(0xC0, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x99, 0xEB, 0xE1, 0xFF), 45);
        brush.Freeze(); return brush;
    }

    private static string CompactCapacity(double used, double total) => total >= 1024
        ? (used > 0 && used < 10.24 ? $"{used:0.0}G / {total / 1024:0.00}T" : $"{used / 1024:0.00} / {total / 1024:0.00} TB")
        : $"{used:0.#} / {total:0} GB";
    private Brush FindBrush(string name) => (Brush)FindResource(name);
    private TextBlock Text(double size, string brush, bool number) => new()
    {
        FontSize = size, Foreground = FindBrush(brush), TextTrimming = TextTrimming.CharacterEllipsis,
        FontFamily = (System.Windows.Media.FontFamily)FindResource("NumberFont"), FontWeight = number ? FontWeights.Bold : FontWeights.Normal
    };
}
