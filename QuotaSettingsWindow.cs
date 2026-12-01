using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CyberTelemetry.Configuration;
using CyberTelemetry.Services;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBox = System.Windows.Controls.TextBox;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using Orientation = System.Windows.Controls.Orientation;
using Control = System.Windows.Controls.Control;

namespace CyberTelemetry;

public sealed class QuotaSettingsWindow : Window
{
    private static readonly string[] ProviderIds = ["codex", "custom"];
    private readonly List<QuotaSourceSettings> _sources;
    private readonly ListBox _list = new() { DisplayMemberPath = nameof(QuotaSourceSettings.Name) };
    private readonly TextBox _name = new(), _origin = new(), _weekLabel = new(), _sessionLabel = new();
    private readonly TextBox _weekValue = new(), _sessionValue = new(), _weekReset = new(), _sessionReset = new();
    private readonly ComboBox _provider = new();
    private readonly CheckBox _enabled = new() { Content = "在面板上显示", Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkRed, FontSize = 13 };
    private int _editing = -1;
    private bool _changing;
    public IReadOnlyList<QuotaSourceSettings> Result => _sources;

    public QuotaSettingsWindow(IEnumerable<QuotaSourceSettings> sources)
    {
        _sources = JsonSerializer.Deserialize<List<QuotaSourceSettings>>(JsonSerializer.Serialize(sources)) ?? [];
        Title = "AI 额度来源"; Width = 640; Height = 660; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ShowInTaskbar = false;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI"); FontSize = 14;
        Background = (Brush)FindResource("PanelBackgroundBrush"); Foreground = (Brush)FindResource("PrimaryTextBrush");
        var root = new Grid { Margin = new Thickness(24) }; Content = root;
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        root.RowDefinitions.Add(new RowDefinition()); root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(56) });
        root.Children.Add(new TextBlock { Text = "AI 额度监控 · 自定义来源", FontSize = 22, FontWeight = FontWeights.Medium });
        var body = new Grid(); Grid.SetRow(body, 1); root.Children.Add(body);
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(158) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) }); body.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new DockPanel(); body.Children.Add(left);
        var operations = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        DockPanel.SetDock(operations, Dock.Bottom); left.Children.Add(operations);
        operations.Children.Add(ActionButton("添加", () => { if (!SaveEditor()) return; if (_sources.Count >= 12) { _error.Text = "最多配置 12 个来源。"; return; } _sources.Add(new()); RefreshList(_sources.Count - 1); }));
        operations.Children.Add(ActionButton("移除", () => { if (_editing < 0) return; _sources.RemoveAt(_editing); _editing = -1; RefreshList(Math.Max(0, _sources.Count - 1)); }));
        left.Children.Add(_list);
        var form = new StackPanel(); Grid.SetColumn(form, 2); body.Children.Add(form);
        _provider.Items.Add("Codex · 自动读取");
        _provider.Items.Add("自定义 · 手工数据");
        AddField(form, "来源类型", _provider); AddField(form, "显示名称", _name); AddField(form, "来源说明", _origin);
        var labels = Pair(_weekLabel, _sessionLabel); AddField(form, "外圈 / 内圈名称", labels);
        form.Children.Add(_enabled);
        AddField(form, "自定义剩余百分比（空白 = 未知）", Pair(_weekValue, _sessionValue));
        AddField(form, "自定义重置时间（YYYY-MM-DD HH:mm，可留空）", Pair(_weekReset, _sessionReset));
        form.Children.Add(new TextBlock { Text = "自动来源使用接口的真实周期。手工字段只用于自定义来源。\n每页显示三个来源，更多来源可在面板中翻页。", FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 12), Foreground = (Brush)FindResource("SecondaryTextBrush") });
        form.Children.Add(_error);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(footer, 2); root.Children.Add(footer);
        footer.Children.Add(ActionButton("取消", () => { DialogResult = false; }));
        footer.Children.Add(ActionButton("保存", () => { if (SaveEditor()) DialogResult = true; }));
        _list.SelectionChanged += (_, _) =>
        {
            if (_changing) return;
            if (!SaveEditor()) { _changing = true; _list.SelectedIndex = _editing; _changing = false; return; }
            LoadEditor(_list.SelectedIndex);
        };
        _provider.SelectionChanged += (_, _) =>
        {
            var manual = _provider.SelectedIndex == Array.IndexOf(ProviderIds, "custom");
            _weekValue.IsEnabled = _sessionValue.IsEnabled = _weekReset.IsEnabled = _sessionReset.IsEnabled = manual;
        };
        RefreshList(0);
    }

    private void RefreshList(int index)
    {
        _changing = true; _list.ItemsSource = null; _list.ItemsSource = _sources; _list.SelectedIndex = _sources.Count > 0 ? Math.Min(index, _sources.Count - 1) : -1; _changing = false;
        LoadEditor(_list.SelectedIndex);
    }

    private void LoadEditor(int index)
    {
        _editing = index; _error.Text = "";
        if (index < 0) { _name.Text = _origin.Text = ""; return; }
        var s = _sources[index];
        _name.Text = s.Name; _origin.Text = s.Origin; _weekLabel.Text = s.WeeklyLabel; _sessionLabel.Text = s.SessionLabel;
        var providerIndex = Array.IndexOf(ProviderIds, s.Provider);
        _provider.SelectedIndex = providerIndex < 0 ? Array.IndexOf(ProviderIds, "custom") : providerIndex;
        _enabled.IsChecked = s.Enabled;
        _weekValue.Text = s.WeeklyRemainingPercent?.ToString("0.#", CultureInfo.InvariantCulture) ?? "";
        _sessionValue.Text = s.SessionRemainingPercent?.ToString("0.#", CultureInfo.InvariantCulture) ?? "";
        _weekReset.Text = s.WeeklyResetsAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
        _sessionReset.Text = s.SessionResetsAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
    }

    private bool SaveEditor()
    {
        if (_editing < 0 || _editing >= _sources.Count) return true;
        if (string.IsNullOrWhiteSpace(_name.Text) || _name.Text.Trim().Length > 16) { _error.Text = "名称需为 1–16 个字符。"; return false; }
        try
        {
            var s = _sources[_editing];
            double? Percent(string value) => string.IsNullOrWhiteSpace(value) ? null : double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) && n is >= 0 and <= 100 ? n : throw new FormatException("百分比需在 0–100 之间。");
            DateTimeOffset? Reset(string value) => string.IsNullOrWhiteSpace(value) ? null : DateTimeOffset.TryParse(value, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var date) ? date : throw new FormatException("重置时间格式不正确。");
            var provider = ProviderIds[_provider.SelectedIndex];
            if (provider == "custom")
            {
                s.WeeklyRemainingPercent = Percent(_weekValue.Text); s.SessionRemainingPercent = Percent(_sessionValue.Text);
                s.WeeklyResetsAt = Reset(_weekReset.Text); s.SessionResetsAt = Reset(_sessionReset.Text);
            }
            s.Name = _name.Text.Trim(); s.Origin = _origin.Text.Trim(); s.Enabled = _enabled.IsChecked == true;
            s.WeeklyLabel = string.IsNullOrWhiteSpace(_weekLabel.Text) ? "周" : _weekLabel.Text.Trim()[..Math.Min(_weekLabel.Text.Trim().Length, 8)];
            s.SessionLabel = string.IsNullOrWhiteSpace(_sessionLabel.Text) ? "5h" : _sessionLabel.Text.Trim()[..Math.Min(_sessionLabel.Text.Trim().Length, 8)];
            s.Provider = provider;
            _error.Text = ""; _list.Items.Refresh(); return true;
        }
        catch (FormatException e) { _error.Text = e.Message; return false; }
    }

    private Button ActionButton(string text, Action action)
    {
        var b = new Button { Content = text, Style = (Style)FindResource("PanelButton"), Margin = new Thickness(0, 0, 8, 0) };
        b.Click += (_, _) => action(); return b;
    }
    private static void AddField(StackPanel form, string label, UIElement control)
    {
        form.Children.Add(new TextBlock { Text = label, FontSize = 12, Margin = new Thickness(0, 8, 0, 4) });
        if (control is Control c) { c.Height = 30; c.Padding = new Thickness(7, 4, 7, 4); }
        form.Children.Add(control);
    }
    private static Grid Pair(TextBox a, TextBox b)
    {
        var grid = new Grid { Height = 30 }; grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) }); grid.ColumnDefinitions.Add(new ColumnDefinition());
        a.Padding = b.Padding = new Thickness(7, 4, 7, 4); Grid.SetColumn(b, 2); grid.Children.Add(a); grid.Children.Add(b); return grid;
    }
}
