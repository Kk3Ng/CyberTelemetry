using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CyberTelemetry.Configuration;
using CyberTelemetry.Controls;
using CyberTelemetry.Models;
using CyberTelemetry.Services;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Image = System.Windows.Controls.Image;
using Path = System.IO.Path;
using Rectangle = System.Windows.Shapes.Rectangle;
using Size = System.Windows.Size;

namespace CyberTelemetry;

public partial class MainWindow : Window
{
    public const string Version = "3.0.1";
    private const int QuotaSourcesPerPage = 3;
    private readonly PanelSettings _settings;
    private readonly bool _renderTest;
    private readonly LocalTelemetryCollector _collector;
    private readonly SystemStatusCollector _status;
    private readonly SystemMediaSessionClient _mediaClient = new();
    private readonly WeatherClient _weatherClient;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherTimer _frameTimer;
    private readonly DispatcherTimer _visualTimer;
    private readonly NetworkTrafficSampler _networkSampler = new();
    private readonly ConcurrentQueue<NetworkTrafficSample> _networkSamples = new();
    private DiskTileControl? _diskTotal;
    private DateTimeOffset _lastNetworkSample;
    private double _displayDownload, _displayUpload;
    private long _networkSampleCount;
    private double _maximumVisualMilliseconds;
    private readonly DesktopWindowHost _host;
    private readonly List<CoreWidget> _cores = [];
    private readonly List<ProcessRow> _processRows = [];
    private readonly Dictionary<string, DiskTileControl> _disks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<double> _download = new(), _upload = new();
    private readonly Dictionary<string, QuotaSourceSnapshot> _quotaData = new();
    private readonly List<QuotaProviderControl> _quotaWidgets = [];
    private TelemetrySnapshot? _pendingTelemetry, _lastTelemetry;
    private SystemStatusSnapshot? _pendingStatus, _lastStatus;
    private MediaPlaybackSnapshot? _pendingMedia, _lastMedia;
    private WeatherSnapshot? _weather;
    private string? _lastMediaIdentity;
    private byte[]? _lastArtBytes;
    private string _hardwareStatus = "初始化";
    private int _quotaPage;
    private bool _browserMedia, _compactStorage;
    private DateTimeOffset _nextDiagnostics;
    private double _maximumFrameMilliseconds;
    private long _renderedFrames;
    private QuotaSettingsWindow? _quotaSettingsWindow;
    private bool _savedLivePreview;
    private readonly DateTimeOffset _startedAt = DateTimeOffset.Now;
    private static readonly string[] Weekdays = ["周日", "周一", "周二", "周三", "周四", "周五", "周六"];

    public MainWindow(PanelSettings settings, bool renderTest = false)
    {
        _settings = settings;
        _renderTest = renderTest;
        _collector = new(settings.PinnedNetworkDrive, settings.CpuTemperatureBridgePath);
        _status = new(settings.PingHost);
        _weatherClient = new(settings);
        _host = new(this, settings, _collector.InvalidateDisks);
        InitializeComponent();
        Topmost = settings.AlwaysOnTop && !renderTest;
        _frameTimer = new DispatcherTimer(DispatcherPriority.Render);
        _frameTimer.Tick += (_, _) =>
        {
            var watch = Stopwatch.StartNew();
            _host.Refresh();
            if (_host.IsVisible) RenderFrame();
            _maximumFrameMilliseconds = Math.Max(_maximumFrameMilliseconds, watch.Elapsed.TotalMilliseconds);
            _renderedFrames++;
            if (_settings.SaveLocalDiagnostics && DateTimeOffset.Now >= _nextDiagnostics) WriteDiagnostics();
            AlignTimer();
        };
        _visualTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(settings.SoftwareRendering || RenderCapability.Tier == 0 ? 100 : 50) };
        _visualTimer.Tick += (_, _) => RenderVisuals();
        NetworkTrend.ToolTip = "蓝：下载（左上量程） · 玫红：上传（右上量程）\n每秒采集，最多 60 点；曲线平滑滚动，量程缓升慢降，保留最近 60 秒。";
        PingText.ToolTip = $"每 5 秒 Ping {settings.PingHost}，超时 1 秒";
        ProcessHeaderText.ToolTip = "GPU Engine 计数器每 3 秒批量读取，同名进程合并；\n条长以当前最高占用（至少 10%）为满格，右列为工作集内存。";
        CreateCoreWidgets(CpuTopologyService.Read(Environment.ProcessorCount));
        CreateProcessRows();
        CreateQuotaWidgets();
        WeatherTemperatureText.ToolTip = settings.WeatherLocationName;
        _weather = _weatherClient.ReadCache();
        UpdateWeather();
        UpdateClock(DateTimeOffset.Now);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e) { if (!_renderTest) _host.Attach(); }
    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_renderTest) return;
        _host.CorrectBounds();
        UpdateLayout();
        AlignTimer(); _frameTimer.Start();
        _visualTimer.Start();
        _ = Task.Run(() => NetworkLoop(_lifetime.Token));
        _ = Task.Run(() => PerformanceLoop(_lifetime.Token));
        _ = Task.Run(() => StatusLoop(_lifetime.Token));
        if (_settings.EnableCodexQuota) _ = Task.Run(() => CodexLoop(_lifetime.Token));
        _ = Task.Run(() => WeatherLoop(_lifetime.Token));
        _mediaClient.SnapshotReceived += s => Interlocked.Exchange(ref _pendingMedia, s);
        _ = Task.Run(async () =>
        {
            try { await _mediaClient.RunAsync(_lifetime.Token); }
            catch (OperationCanceledException) { }
            catch { Interlocked.Exchange(ref _pendingMedia, MediaPlaybackSnapshot.Empty); }
        });
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        _frameTimer.Stop(); _visualTimer.Stop(); _lifetime.Cancel(); _host.Dispose(); _weatherClient.Dispose(); _status.Dispose();
    }

    private void AlignTimer() => _frameTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(50, 1000 - DateTimeOffset.Now.Millisecond));

    private async Task NetworkLoop(CancellationToken token)
    {
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await cadence.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_host.IsVisible) { _networkSampler.Reset(); continue; }
                if (_networkSampler.Read() is { } sample)
                {
                    _networkSamples.Enqueue(sample);
                    while (_networkSamples.Count > NetworkTrendControl.MaximumPoints) _networkSamples.TryDequeue(out _);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // 主频、磁盘吞吐、进程 GPU 占用与延迟：独立低频循环，面板隐藏时暂停。
    private async Task StatusLoop(CancellationToken token)
    {
        using var cadence = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await cadence.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                if (!_host.IsVisible) { _status.Reset(); continue; }
                try { Interlocked.Exchange(ref _pendingStatus, _status.Sample()); }
                catch { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RenderVisuals()
    {
        if (!_host.IsVisible) return;
        var watch = Stopwatch.StartNew();
        var now = DateTimeOffset.Now;
        while (_networkSamples.TryDequeue(out var sample))
        {
            var delta = _lastNetworkSample == default ? 1 : Math.Clamp((sample.Timestamp - _lastNetworkSample).TotalSeconds, 0, 1);
            var blend = 1 - Math.Exp(-delta / .4);
            _displayDownload += (sample.Download - _displayDownload) * blend;
            _displayUpload += (sample.Upload - _displayUpload) * blend;
            NetworkTrend.AddSample(sample.Timestamp, sample.Download, sample.Upload);
            _lastNetworkSample = sample.Timestamp;
            _networkSampleCount++;
            SetRate(DownloadValueText, DownloadUnitText, _displayDownload);
            SetRate(UploadValueText, UploadUnitText, _displayUpload);
        }
        NetworkTrend.Advance(now);
        DownloadScaleText.Text = NetworkTrendControl.AxisLabel(NetworkTrend.DownloadScale);
        UploadScaleText.Text = NetworkTrendControl.AxisLabel(NetworkTrend.UploadScale);
        if (_lastNetworkSample != default && now - _lastNetworkSample > TimeSpan.FromSeconds(3))
        {
            DownloadValueText.Text = UploadValueText.Text = "—"; DownloadUnitText.Text = UploadUnitText.Text = "";
        }
        _maximumVisualMilliseconds = Math.Max(_maximumVisualMilliseconds, watch.Elapsed.TotalMilliseconds);
    }

    private static void SetRate(TextBlock value, TextBlock unit, double kb)
    {
        if (kb >= 1024)
        {
            var mb = kb / 1024;
            value.Text = mb.ToString(mb >= 100 ? "0" : "0.0", CultureInfo.InvariantCulture); unit.Text = "MB/s";
        }
        else { value.Text = kb.ToString("0", CultureInfo.InvariantCulture); unit.Text = "KB/s"; }
    }

    private async Task PerformanceLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var cycle = Stopwatch.StartNew();
            if (_host.IsVisible)
            {
                try
                {
                    var snapshot = await _collector.ReadAsync(token).ConfigureAwait(false);
                    Interlocked.Exchange(ref _pendingTelemetry, snapshot);
                    _hardwareStatus = "本机采集正常";
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch { _hardwareStatus = "采集暂不可用，保留上次数据"; }
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(100, Math.Max(1000, _settings.PerformanceRefreshMilliseconds) - cycle.Elapsed.TotalMilliseconds)), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task CodexLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                await using var client = new CodexAppServerClient(_settings.CodexExecutable, _settings.CodexRefreshMinutes);
                client.SnapshotReceived += snapshot => Dispatcher.BeginInvoke(new Action(() =>
                {
                    _quotaData["codex"] = ConvertCodex(snapshot);
                    UpdateQuotaWidgets();
                }));
                await client.RunAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_quotaData.TryGetValue("codex", out var old)) _quotaData["codex"] = old with { Status = "缓存 · Codex 连接暂不可用" };
                    else _quotaData["codex"] = EmptyQuota("codex", "Codex", "OpenAI", "Codex 连接暂不可用");
                    UpdateQuotaWidgets();
                });
            }
            try { await Task.Delay(TimeSpan.FromSeconds(30), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task WeatherLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                var value = await _weatherClient.ReadAsync(token).ConfigureAwait(false);
                await Dispatcher.InvokeAsync(() => { _weather = value; UpdateWeather(); });
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
            catch
            {
                await Dispatcher.InvokeAsync(() => WeatherTemperatureText.ToolTip = _weather is null ? _settings.WeatherLocationName + " · 中国天气网暂不可用" : $"{_settings.WeatherLocationName} · 中国天气网缓存 {_weather.ObservedAt:HH:mm}");
            }
            try { await Task.Delay(TimeSpan.FromMinutes(Math.Max(5, _settings.WeatherRefreshMinutes)), token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void RenderFrame()
    {
        // 时钟、性能、播放进度在同一次 Dispatcher 帧中提交，不再各自刷新。
        var now = DateTimeOffset.Now;
        var hardware = Interlocked.Exchange(ref _pendingTelemetry, null);
        if (hardware is not null) { _lastTelemetry = hardware; UpdateTelemetry(hardware); }
        var status = Interlocked.Exchange(ref _pendingStatus, null);
        if (status is not null) { _lastStatus = status; UpdateStatus(status); }
        var media = Interlocked.Exchange(ref _pendingMedia, null);
        if (media is not null) _lastMedia = media;
        if (_lastMedia is not null) UpdateMedia(_lastMedia, now);
        UpdateClock(now);
        foreach (var widget in _quotaWidgets) widget.RefreshCountdowns();
        if (_lastTelemetry is not null && now - _lastTelemetry.Timestamp > TimeSpan.FromSeconds(15))
        {
            CpuValueText.Text = GpuValueText.Text = MemoryValueText.Text = "—";
            CpuTemperatureText.Text = "—"; GpuTemperatureRun.Text = "—"; GpuPowerText.Text = "—";
        }
        if (_lastStatus is not null && now - _lastStatus.Timestamp > TimeSpan.FromSeconds(15))
        {
            UpdateCoreFrequencies(null, null);
            DiskIoText.Text = "—"; PingText.Text = "—";
        }
    }

    private void UpdateClock(DateTimeOffset now)
    {
        MainClock.Time = now.ToString("HH:mm:ss");
        DateRun.Text = $"{now.Month}月{now.Day}日";
        WeekRun.Text = "  " + Weekdays[(int)now.DayOfWeek];
    }

    private void UpdateWeather()
    {
        if (_weather is null) return;
        WeatherTemperatureText.Text = $"{_weather.Temperature:0.#}°";
        WeatherConditionText.Text = _weather.Condition;
        WeatherIconView.Kind = WeatherIcon.FromCondition(_weather.Condition);
        WeatherDetailsText.Text = $"{_weather.Wind} · 湿度 {_weather.Humidity}";
        WeatherTemperatureText.ToolTip = $"{_weather.Location} · 中国天气网 · {(_weather.IsStale ? "缓存 " : "")}{_weather.ObservedAt:MM/dd HH:mm}";
    }

    private void UpdateTelemetry(TelemetrySnapshot s)
    {
        CpuValueText.Text = $"{s.CpuAverage:0}"; CpuGauge.Value = s.CpuAverage;
        CpuTemperatureText.Text = s.CpuTemperature is { } t ? $"{t:0}°C" : "—";
        CpuTemperatureText.Foreground = FindBrush(s.CpuTemperature >= 90 ? "WarnTextBrush" : "PrimaryTextBrush");
        CpuTemperatureChip.ToolTip = s.CpuTemperature is null ? "当前没有可用的 CPU 温度传感器接口，不显示伪造的 0°C。" : "CPU Package 包温 · Intel DTS，每 5 秒采集";
        GpuValueText.Text = s.GpuUsage is { } usage ? $"{usage:0}" : "—";
        GpuGauge.Value = s.GpuUsage ?? 0;
        GpuTemperatureRun.Text = s.GpuTemperature is { } temperature ? $"{temperature:0}" : "—";
        GpuTemperatureRun.Foreground = FindBrush(s.GpuTemperature >= 80 ? "WarnTextBrush" : "PrimaryTextBrush");
        GpuTemperatureBar.Value = s.GpuTemperature ?? 0;
        GpuTemperatureBar.Fill = FindBrush(s.GpuTemperature >= 80 ? "WarnGradient" : "GpuTempGradient");
        SetValueUnits(GpuPowerText, s.GpuPowerWatts is { } watts ? [($"{watts:0}", false), (" W", true)] : [("—", false)]);
        MemoryValueText.Text = $"{s.MemoryPercent:0}"; MemoryGauge.Value = s.MemoryPercent;
        if (TryParseCapacity(s.MemoryCapacity, out var usedMemory, out var totalMemory))
        {
            MemoryUsedText.Text = usedMemory.ToString("0.0", CultureInfo.InvariantCulture);
            MemoryTotalText.Text = $"/ {totalMemory.ToString("0.0", CultureInfo.InvariantCulture)} GB";
            MemoryAvailableText.Text = $"可用 {Math.Max(0, totalMemory - usedMemory).ToString("0.0", CultureInfo.InvariantCulture)} GB";
        }
        if (TryParseCapacity(s.VramCapacity, out var usedVram, out var totalVram))
        {
            VramValueRun.Text = usedVram.ToString("0.0", CultureInfo.InvariantCulture);
            VramCapacityRun.Text = $"/{totalVram.ToString("0.#", CultureInfo.InvariantCulture)}G";
            VramBar.Value = s.VramPercent;
        }
        else { VramValueRun.Text = "—"; VramCapacityRun.Text = " 不可用"; VramBar.Value = 0; }
        foreach (var core in _cores)
        {
            var values = core.Indices.Where(i => i < s.CpuPerCore.Count).Select(i => s.CpuPerCore[i]).ToArray();
            var load = values.Length == 0 ? 0 : Math.Clamp(values.Average(), 0, 100);
            core.Fill.Height = Math.Max(3, core.Height * load / 100);
            core.Fill.Background = FindBrush(load >= 90 ? "HotBarGradient" : core.Performance ? "CpuBarGradient" : "ECoreBarGradient");
            core.Track.ToolTip = $"{core.Label} · {load:0}%";
        }
        UpdateDisks(s.Disks);
    }

    private void UpdateStatus(SystemStatusSnapshot s)
    {
        UpdateCoreFrequencies(s.PerformanceCoreGhz, s.EfficiencyCoreGhz);
        var uptime = s.Uptime;
        SetValueUnits(UptimeText, uptime.TotalDays >= 1
            ? [($"{(int)uptime.TotalDays}", false), ("天 ", true), ($"{uptime.Hours:00}", false), ("时 ", true), ($"{uptime.Minutes:00}", false), ("分", true)]
            : [($"{uptime.Hours}", false), ("时 ", true), ($"{uptime.Minutes:00}", false), ("分", true)]);
        SetValueUnits(PingText, s.PingMilliseconds is { } ping ? [($"{ping:0}", false), (" ms", true)] : [("—", false)]);
        PingText.Foreground = FindBrush(s.PingMilliseconds >= 150 ? "WarnTextBrush" : "PrimaryTextBrush");
        if (s.DiskReadBytesPerSecond is { } read && s.DiskWriteBytesPerSecond is { } write)
        {
            var (readText, unit) = FormatThroughput(read, write);
            var (writeText, _) = FormatThroughput(write, read);
            SetValueUnits(DiskIoText, [(readText, false), ("/", true), (writeText, false), (" " + unit, true)]);
        }
        else DiskIoText.Text = "—";
        ProcessHeaderText.Text = s.GpuProcessCountersAvailable ? "按 GPU 占用排序 · 右列内存" : "GPU 计数器不可用 · 按内存排序";
        UpdateProcesses(s.Processes);
    }

    private static (string Value, string Unit) FormatThroughput(double bytes, double other)
    {
        var max = Math.Max(bytes, other);
        if (max >= 1024 * 1024 * 1024d) return ((bytes / 1024 / 1024 / 1024).ToString("0.00", CultureInfo.InvariantCulture), "GB/s");
        if (max >= 1024 * 1024d) return ((bytes / 1024 / 1024).ToString(max >= 100 * 1024 * 1024d ? "0" : "0.0", CultureInfo.InvariantCulture), "MB/s");
        return ((bytes / 1024).ToString("0", CultureInfo.InvariantCulture), "KB/s");
    }

    // 数值 + 小号单位的组合文本；内容不变时不重建 Inlines。
    private void SetValueUnits(TextBlock target, (string Text, bool Unit)[] parts)
    {
        var key = string.Join("\u001f", parts.Select(p => p.Text));
        if (target.Tag as string == key) return;
        target.Tag = key;
        target.Inlines.Clear();
        foreach (var (text, unit) in parts)
            target.Inlines.Add(unit ? new Run(text) { FontSize = 12, FontWeight = FontWeights.Medium, Foreground = FindBrush("SecondaryTextBrush") } : new Run(text));
    }

    private static bool TryParseCapacity(string text, out double used, out double total)
    {
        used = total = 0;
        var parts = text.Replace("GB", "", StringComparison.OrdinalIgnoreCase).Split('/', StringSplitOptions.TrimEntries);
        return parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out used)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out total) && total > 0;
    }

    private void UpdateCoreFrequencies(double? performance, double? efficiency)
    {
        static string Format(double? ghz) => ghz is { } value ? $"  ·  {value:0.0} GHz" : "  ·  —";
        PCoreFrequencyRun.Text = Format(performance);
        ECoreFrequencyRun.Text = string.IsNullOrEmpty(ECoreLabelRun.Text) ? "" : Format(efficiency);
    }

    private void CreateCoreWidgets(IReadOnlyList<CpuCoreDescriptor> topology)
    {
        _cores.Clear(); PCoreGrid.Children.Clear(); ECoreGrid.Children.Clear();
        var groups = topology.GroupBy(c => (c.IsPerformanceCore, c.PhysicalCoreIndex)).ToArray();
        // 使用同一物理核心的线程均值，8P + 8E 不会挤成 24 根细线。
        var pCount = groups.Count(g => g.Key.IsPerformanceCore);
        var eCount = groups.Length - pCount;
        PCoreLabelRun.Text = eCount > 0 ? "P 核" : "核心占用"; PCoreDetailRun.Text = eCount > 0 ? $"  {pCount} 性能核心" : $"  {pCount} 核";
        ECoreLabelRun.Text = eCount > 0 ? "E 核" : ""; ECoreDetailRun.Text = eCount > 0 ? $"  {eCount} 能效核心" : "当前系统未提供 P / E 分类";
        UpdateCoreFrequencies(null, null);
        var index = 0;
        foreach (var group in groups)
        {
            var performance = group.Key.IsPerformanceCore;
            var height = performance ? 50d : 36d;
            var track = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x14, 0x1E, 0x3C, 0x82)), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(performance ? 7 : 5), Margin = new Thickness(0, 0, 6, 0), ClipToBounds = true
            };
            var fill = new Border { Background = FindBrush(performance ? "CpuBarGradient" : "ECoreBarGradient"), Height = 3, VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(performance ? 6 : 4) };
            track.Child = fill;
            (performance ? PCoreGrid : ECoreGrid).Children.Add(track);
            _cores.Add(new(track, fill, group.Select(c => c.LogicalIndex).ToArray(), performance, height - 2, $"{(performance ? "P" : "E")} 核 #{++index}"));
        }
    }

    private void CreateProcessRows()
    {
        ProcessList.Children.Clear(); _processRows.Clear();
        for (var i = 0; i < 5; i++)
        {
            var row = new Grid { Height = 22, Margin = new Thickness(0, i == 0 ? 0 : 4, 0, 0) };
            foreach (var width in new[] { 22d, 9, -1, 8, 84, 8, 50, 8, 62 })
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = width < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
            var badge = new Border { Width = 22, Height = 22, CornerRadius = new CornerRadius(7) };
            var letter = new TextBlock { FontFamily = (FontFamily)FindResource("NumberFont"), FontWeight = FontWeights.Bold, FontSize = 11.5, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            badge.Child = letter;
            var icon = new Image { Width = 20, Height = 20, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
            var name = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Foreground = FindBrush("PrimaryTextBrush"), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var bar = new GradientBar { Height = 6, Fill = FindBrush("ProcGradient"), VerticalAlignment = VerticalAlignment.Center };
            var percent = new TextBlock { FontFamily = (FontFamily)FindResource("NumberFont"), FontSize = 13.5, FontWeight = FontWeights.Bold, Foreground = FindBrush("PrimaryTextBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            var memory = new TextBlock { FontFamily = (FontFamily)FindResource("NumberFont"), FontSize = 13, FontWeight = FontWeights.Medium, Foreground = FindBrush("SecondaryTextBrush"), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(name, 2); Grid.SetColumn(bar, 4); Grid.SetColumn(percent, 6); Grid.SetColumn(memory, 8);
            row.Children.Add(badge); row.Children.Add(icon); row.Children.Add(name); row.Children.Add(bar); row.Children.Add(percent); row.Children.Add(memory);
            row.Visibility = Visibility.Hidden;
            ProcessList.Children.Add(row);
            _processRows.Add(new(row, badge, letter, icon, name, bar, percent, memory));
        }
    }

    private void UpdateProcesses(IReadOnlyList<ProcessUsage> processes)
    {
        var top = Math.Max(10, processes.Count == 0 ? 0 : processes.Max(p => p.GpuPercent));
        for (var i = 0; i < _processRows.Count; i++)
        {
            var row = _processRows[i];
            if (i >= processes.Count) { row.Row.Visibility = Visibility.Hidden; continue; }
            var p = processes[i];
            row.Row.Visibility = Visibility.Visible;
            row.Name.Text = p.DisplayName;
            row.Row.ToolTip = $"{p.Name}.exe · GPU {p.GpuPercent:0.0}% · 内存 {FormatBytes(p.MemoryBytes)}";
            row.Icon.Source = p.Icon;
            row.Badge.Visibility = p.Icon is null ? Visibility.Visible : Visibility.Collapsed;
            row.Letter.Text = p.Name.Length > 0 ? char.ToUpperInvariant(p.Name[0]).ToString() : "?";
            row.Badge.Background = BadgeBrush(p.Name);
            row.Bar.Value = p.GpuPercent / top * 100;
            row.Percent.Text = $"{p.GpuPercent:0.0}%";
            row.Memory.Text = FormatBytes(p.MemoryBytes);
        }
    }

    private static readonly Color[] BadgeColors = [Color.FromRgb(0x42, 0x85, 0xF4), Color.FromRgb(0x1D, 0xB9, 0x54), Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0xFF, 0x8A, 0x3D), Color.FromRgb(0xE0, 0x40, 0x8F), Color.FromRgb(0x0B, 0x9F, 0xC4), Color.FromRgb(0x5E, 0x6A, 0x86)];
    private static readonly Dictionary<string, Brush> BadgeCache = new(StringComparer.OrdinalIgnoreCase);
    private static Brush BadgeBrush(string name)
    {
        if (BadgeCache.TryGetValue(name, out var cached)) return cached;
        var hash = name.ToLowerInvariant().Aggregate(17, (h, c) => h * 31 + c);
        var brush = new SolidColorBrush(BadgeColors[Math.Abs(hash % BadgeColors.Length)]); brush.Freeze();
        return BadgeCache[name] = brush;
    }

    private static string FormatBytes(long bytes) => bytes >= 1L << 30
        ? $"{bytes / (double)(1L << 30):0.00} GB" : $"{bytes / (double)(1L << 20):0} MB";

    private void UpdateDisks(IReadOnlyList<DiskSnapshot> all)
    {
        var limit = Math.Clamp(_settings.MaximumDisks, 1, 7);
        var selected = all.OrderBy(d => d.Drive == "C" ? 0 : d.Drive == _settings.PinnedNetworkDrive ? 1 : 2)
            .ThenBy(d => d.Drive).Take(limit).OrderBy(d => d.Drive).ToArray();
        var keys = selected.Select(d => d.Drive).ToArray();
        if (!_disks.Keys.SequenceEqual(keys, StringComparer.OrdinalIgnoreCase) || _diskTotal is null)
        {
            _disks.Clear(); DiskGrid.Children.Clear(); DiskGrid.RowDefinitions.Clear(); DiskGrid.ColumnDefinitions.Clear();
            // ≤4 卷：卷 + 汇总单行平分；5–7 卷：4 列两行，汇总卡占满最后一行剩余列。
            var columns = selected.Length + 1 <= 5 ? selected.Length + 1 : 4;
            var rows = (int)Math.Ceiling((selected.Length + 1d) / columns);
            var compact = rows > 1;
            for (var i = 0; i < columns; i++) DiskGrid.ColumnDefinitions.Add(new ColumnDefinition());
            for (var i = 0; i < rows; i++) DiskGrid.RowDefinitions.Add(new RowDefinition());
            DiskTileControl AddTile(int index, bool total = false)
            {
                var column = index % columns;
                var span = total ? columns - column : 1;
                var tile = new DiskTileControl { Margin = new Thickness(0, 0, column + span < columns ? (compact ? 8 : 10) : 0, index / columns < rows - 1 ? 8 : 0) };
                tile.SetCompact(compact || columns >= 5);
                Grid.SetColumn(tile, column); Grid.SetRow(tile, index / columns); Grid.SetColumnSpan(tile, span); DiskGrid.Children.Add(tile);
                return tile;
            }
            for (var i = 0; i < selected.Length; i++) _disks.Add(selected[i].Drive, AddTile(i));
            _diskTotal = AddTile(selected.Length, true);
            ApplyStorageLayout(compact);
        }
        StorageSummaryText.Text = $"{selected.Length} / 7 个卷" + (all.Count > limit ? $" · 另 {all.Count - limit} 个" : "");
        foreach (var disk in selected) _disks[disk.Drive].Update(disk);
        var online = selected.Where(d => d.IsOnline).ToArray();
        _diskTotal?.Update(new DiskSnapshot("", online.Sum(d => d.UsedGb), online.Sum(d => d.TotalGb))
        { IsOnline = online.Length > 0, Status = "等待读取" }, aggregate: true, volumeCount: online.Length);
    }

    // 两行磁盘时，其余模块按比例让出空间，媒体卡保持可读。
    private void ApplyStorageLayout(bool compact)
    {
        _compactStorage = compact;
        StorageRow.Height = new GridLength(compact ? 214 : 150);
        CpuRow.Height = new GridLength(compact ? 186 : 196);
        TrioRow.Height = new GridLength(compact ? 166 : 174);
        StatusRow.Height = new GridLength(compact ? 182 : 190);
        DiskGrid.Margin = new Thickness(0, compact ? 9 : 11, 0, 0);
        ProcessList.Margin = new Thickness(0, compact ? 7 : 10, 0, 0);
        for (var i = 0; i < _processRows.Count; i++)
        {
            _processRows[i].Row.Height = compact ? 20 : 22;
            _processRows[i].Row.Margin = new Thickness(0, i == 0 ? 0 : compact ? 3 : 4, 0, 0);
        }
        ConfigureMediaLayout();
    }

    private void CreateQuotaWidgets()
    {
        _quotaWidgets.Clear(); QuotaProvidersGrid.Children.Clear(); QuotaProvidersGrid.ColumnDefinitions.Clear();
        var enabled = _settings.QuotaSources.Where(s => s.Enabled).ToArray();
        var pages = Math.Max(1, (enabled.Length + QuotaSourcesPerPage - 1) / QuotaSourcesPerPage);
        _quotaPage = Math.Clamp(_quotaPage, 0, pages - 1);
        QuotaPager.Visibility = pages > 1 ? Visibility.Visible : Visibility.Collapsed;
        QuotaPageText.Text = $"{_quotaPage + 1}/{pages}";
        var pageSources = enabled.Skip(_quotaPage * QuotaSourcesPerPage).Take(QuotaSourcesPerPage).ToArray();
        for (var i = 0; i < pageSources.Length; i++)
        {
            if (i > 0)
            {
                QuotaProvidersGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(31) });
                var divider = new Rectangle { Width = 1, Fill = FindBrush("DividerBrush"), Margin = new Thickness(0, 6, 0, 4), HorizontalAlignment = HorizontalAlignment.Center };
                Grid.SetColumn(divider, QuotaProvidersGrid.ColumnDefinitions.Count - 1); QuotaProvidersGrid.Children.Add(divider);
            }
            var column = QuotaProvidersGrid.ColumnDefinitions.Count;
            QuotaProvidersGrid.ColumnDefinitions.Add(new ColumnDefinition());
            var control = new QuotaProviderControl(pageSources[i]) { VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(control, column); QuotaProvidersGrid.Children.Add(control); _quotaWidgets.Add(control);
        }
        if (enabled.Length == 0) QuotaProvidersGrid.Children.Add(new TextBlock { Text = "未启用额度来源", FontSize = 16, Foreground = FindBrush("SecondaryTextBrush"), VerticalAlignment = VerticalAlignment.Center });
        UpdateQuotaWidgets();
    }

    private void UpdateQuotaWidgets()
    {
        foreach (var widget in _quotaWidgets)
        {
            var config = _settings.QuotaSources.First(s => s.Id == widget.SourceId);
            QuotaSourceSnapshot? data;
            if (config.Provider == "custom")
                data = new(config.Id, config.Name, config.Origin, new(config.WeeklyLabel, config.WeeklyRemainingPercent, config.WeeklyResetsAt), new(config.SessionLabel, config.SessionRemainingPercent, config.SessionResetsAt), "自定义 · 手工数据", DateTimeOffset.Now);
            else _quotaData.TryGetValue(config.Provider, out data);
            widget.Update(data, config);
        }
    }

    private void QuotaPrevious_Click(object sender, RoutedEventArgs e) { _quotaPage = Math.Max(0, _quotaPage - 1); CreateQuotaWidgets(); }
    private void QuotaNext_Click(object sender, RoutedEventArgs e) { _quotaPage++; CreateQuotaWidgets(); }
    private void QuotaSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_quotaSettingsWindow is not null) { _quotaSettingsWindow.Activate(); return; }
        var dialog = new QuotaSettingsWindow(_settings.QuotaSources) { Owner = this, Topmost = true };
        _quotaSettingsWindow = dialog;
        try
        {
            if (dialog.ShowDialog() == true)
            {
                var previous = _settings.QuotaSources;
                _settings.QuotaSources = dialog.Result.ToList();
                try { _settings.Save(); CreateQuotaWidgets(); }
                catch { _settings.QuotaSources = previous; System.Windows.MessageBox.Show(this, "配置保存失败，请检查文件权限。", "AI 额度来源"); }
            }
        }
        finally { _quotaSettingsWindow = null; }
    }

    public static QuotaSourceSnapshot ConvertCodex(CodexQuotaSnapshot snapshot)
    {
        var windows = new[] { snapshot.Primary, snapshot.Secondary }.OfType<QuotaWindow>().Where(w => w.BucketName is null).ToArray();
        var longer = windows.Where(w => w.WindowDurationMinutes >= 1440).OrderByDescending(w => w.WindowDurationMinutes).FirstOrDefault();
        var shorter = windows.Where(w => w.WindowDurationMinutes is > 0 and < 1440).OrderBy(w => w.WindowDurationMinutes).FirstOrDefault();
        QuotaMetric Metric(QuotaWindow? window, string fallback) => new(window is null ? fallback : FormatDuration(window.WindowDurationMinutes), window?.RemainingPercent, window?.ResetsAt);
        return new("codex", "Codex", "OpenAI", Metric(longer, "周"), Metric(shorter, "5h"), "已同步 · 剩余额度", snapshot.ReceivedAt);
    }

    private static QuotaSourceSnapshot EmptyQuota(string id, string name, string origin, string state) =>
        new(id, name, origin, new("周", null, null), new("5h", null, null), state, DateTimeOffset.Now);

    private void UpdateMedia(MediaPlaybackSnapshot media, DateTimeOffset now)
    {
        var browser = IsBrowser(media.SourceAppId);
        if (_browserMedia != browser) { _browserMedia = browser; ConfigureMediaLayout(); }
        if (!media.HasSession)
        {
            TrackTitleText.Text = "暂无播放"; MediaSubtitleText.Text = "等待音乐或网页视频";
            MusicSourceText.Text = "Windows 媒体会话"; PlayStateIcon.Text = "♪"; MusicPositionText.Text = ""; SetProgress(0);
            SetAlbumArt(null, null); return;
        }
        TrackTitleText.Text = string.IsNullOrWhiteSpace(media.Title) ? "未命名媒体" : media.Title.Trim();
        MediaSubtitleText.Text = string.Join(" · ", new[] { media.Artist.Trim(), media.AlbumTitle.Trim() }.Where(s => s.Length > 0).Distinct());
        MusicSourceText.Text = FormatMediaSource(media.SourceAppId) + (media.IsPlaying ? " · 播放中" : " · 已暂停");
        PlayStateIcon.Text = media.IsPlaying ? "▶" : "❚❚";
        var position = media.IsPlaying ? media.Position + (now - media.ReceivedAt) : media.Position;
        position = TimeSpan.FromSeconds(Math.Clamp(position.TotalSeconds, 0, Math.Max(0, media.Duration.TotalSeconds)));
        MusicPositionText.Text = media.Duration > TimeSpan.Zero ? $"{FormatMediaTime(position)} / {FormatMediaTime(media.Duration)}" : "";
        SetProgress(media.Duration.TotalSeconds > 0 ? position.TotalSeconds / media.Duration.TotalSeconds * 100 : 0);
        SetAlbumArt(media.Identity, media.AlbumArt);
    }

    private void SetProgress(double percent)
    {
        MusicProgress.Value = percent;
        var width = MusicProgressHost.ActualWidth > 0 ? MusicProgressHost.ActualWidth : 0;
        MusicThumb.Margin = new Thickness(Math.Round(width * Math.Clamp(percent, 0, 100) / 100) - 7, 0, 0, 0);
        MusicThumb.Visibility = percent > 0 ? Visibility.Visible : Visibility.Hidden;
    }

    private void ConfigureMediaLayout()
    {
        var bodyHeight = MediaCard.ActualHeight > 0 ? MediaCard.ActualHeight : (_compactStorage ? 128 : 166);
        var compact = bodyHeight < 150;
        var pictureHeight = Math.Clamp(bodyHeight - 40, 80, 128);
        var pictureWidth = _browserMedia ? Math.Round(pictureHeight * 16 / 9) : pictureHeight;
        ArtworkColumn.Width = new GridLength(pictureWidth);
        AlbumArtFrame.Width = AlbumShadow.Width = pictureWidth; AlbumArtFrame.Height = AlbumShadow.Height = pictureHeight;
        AlbumArtImage.Stretch = _browserMedia ? Stretch.Uniform : Stretch.UniformToFill;
        AlbumArtImage.Clip = new RectangleGeometry(new Rect(0, 0, pictureWidth - 2, pictureHeight - 2), 17, 17);
        AlbumArtPlaceholder.Text = _browserMedia ? "▶" : "♬";
        TrackTitleText.TextWrapping = _browserMedia ? TextWrapping.Wrap : TextWrapping.NoWrap;
        TrackTitleText.TextTrimming = TextTrimming.CharacterEllipsis;
        TrackTitleText.FontSize = _browserMedia ? (compact ? 21 : 24) : (compact ? 25 : 28);
        TrackTitleText.LineHeight = _browserMedia ? (compact ? 28 : 32) : (compact ? 33 : 37);
        TrackTitleText.MaxHeight = _browserMedia ? TrackTitleText.LineHeight * 2 + 2 : TrackTitleText.LineHeight + 4;
        MediaTitleRow.Height = new GridLength(_browserMedia ? TrackTitleText.LineHeight * 2 + 4 : TrackTitleText.LineHeight + 4);
        MediaSubtitleRow.Height = new GridLength(_browserMedia && string.IsNullOrWhiteSpace(_lastMedia?.Artist) ? 0 : (compact ? 20 : 24));
        MediaSubtitleText.Visibility = MediaSubtitleRow.Height.Value == 0 ? Visibility.Collapsed : Visibility.Visible;
        MusicProgress.Fill = FindBrush(_browserMedia ? "DiskGradient" : "RainbowGradient");
    }

    private void MediaContent_SizeChanged(object sender, SizeChangedEventArgs e) => ConfigureMediaLayout();

    private void MediaCard_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        MediaCard.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 24, 24);
        ConfigureMediaLayout();
    }

    private void SetAlbumArt(string? identity, byte[]? bytes)
    {
        if (identity == _lastMediaIdentity && ReferenceEquals(bytes, _lastArtBytes)) return;
        _lastMediaIdentity = identity; _lastArtBytes = bytes;
        AlbumArtImage.Source = null; AmbientImage.Source = null; AlbumArtPlaceholder.Visibility = Visibility.Visible;
        if (bytes is null || bytes.Length == 0) return;
        try
        {
            AlbumArtImage.Source = Decode(bytes, 352); AlbumArtPlaceholder.Visibility = Visibility.Collapsed;
            // 封面氛围光：解码成 10px 小图再线性放大，天然柔化，替代实时模糊效果。
            AmbientImage.Source = DecodeSquare(bytes, 10);
        }
        catch { }
    }

    // 中心裁成正方形再缩到极小尺寸：视频横图也不会在氛围光边缘留下硬边。
    private static BitmapSource DecodeSquare(byte[] bytes, int size)
    {
        var source = Decode(bytes, 64);
        var side = Math.Min(source.PixelWidth, source.PixelHeight);
        var cropped = new CroppedBitmap(source, new Int32Rect((source.PixelWidth - side) / 2, (source.PixelHeight - side) / 2, side, side));
        var scaled = new TransformedBitmap(cropped, new ScaleTransform(size / (double)side, size / (double)side));
        scaled.Freeze(); return scaled;
    }

    private static BitmapImage Decode(byte[] bytes, int width)
    {
        using var stream = new MemoryStream(bytes, false);
        var image = new BitmapImage(); image.BeginInit(); image.CacheOption = BitmapCacheOption.OnLoad;
        image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; image.DecodePixelWidth = width; image.StreamSource = stream; image.EndInit(); image.Freeze();
        return image;
    }

    private void WriteDiagnostics()
    {
        _nextDiagnostics = DateTimeOffset.Now.AddSeconds(30);
        var telemetry = _lastTelemetry;
        var status = _lastStatus;
        if (!_savedLivePreview && telemetry is not null && DateTimeOffset.Now - _startedAt > TimeSpan.FromSeconds(10))
        {
            try { Capture(Path.Combine(AppContext.BaseDirectory, "panel-live.png")); _savedLivePreview = true; }
            catch { }
        }
        var diagnostic = new
        {
            version = Version, timestamp = DateTimeOffset.Now, window = _host.Diagnostics(), hardwareStatus = _hardwareStatus,
            rendering = new { theme = "ice-glass", softwareOnly = _settings.SoftwareRendering, tier = RenderCapability.Tier >> 16, glassAnimated = false, chartTransformFramesPerSecond = 1000 / _visualTimer.Interval.TotalMilliseconds, chartCurveRebuilds = NetworkTrend.CurveRebuilds },
            cpu = telemetry?.CpuAverage, gpu = telemetry?.GpuUsage, gpuPowerWatts = telemetry?.GpuPowerWatts, memory = telemetry?.MemoryPercent, cpuTemperature = telemetry?.CpuTemperature,
            status = status is null ? null : new { pCoreGhz = status.PerformanceCoreGhz, eCoreGhz = status.EfficiencyCoreGhz, diskRead = status.DiskReadBytesPerSecond, diskWrite = status.DiskWriteBytesPerSecond, pingMs = status.PingMilliseconds, gpuProcessCounters = status.GpuProcessCountersAvailable, processes = status.Processes.Count, processSampleMilliseconds = Math.Round(_status.LastProcessSampleDuration.TotalMilliseconds, 1) },
            disks = telemetry?.Disks.Select(d => new { drive = d.Drive, online = d.IsOnline, kind = d.Kind, totalGb = d.IsOnline ? (double?)d.TotalGb : null }),
            weather = _weather is null ? null : new { location = _weather.Location, observed = _weather.ObservedAt, temperature = _weather.Temperature },
            quotas = _quotaData.Select(p => new { provider = p.Key, status = p.Value.Status, received = p.Value.ReceivedAt, weeklyKnown = p.Value.Weekly.RemainingPercent is not null, sessionKnown = p.Value.Session.RemainingPercent is not null }),
            frames = _renderedFrames, maxFrameMilliseconds = Math.Round(_maximumFrameMilliseconds, 2),
            network = new { samples = _networkSampleCount, chartPoints = NetworkTrend.SampleCount, maximumPoints = NetworkTrendControl.MaximumPoints, downloadScale = NetworkTrend.DownloadScale, uploadScale = NetworkTrend.UploadScale, sampleMilliseconds = 1000, scaleRiseSeconds = NetworkTrendControl.ScaleRiseSeconds, scaleFallSeconds = NetworkTrendControl.ScaleFallSeconds, animationMilliseconds = _visualTimer.Interval.TotalMilliseconds, maxVisualSubmitMilliseconds = Math.Round(_maximumVisualMilliseconds, 2) },
            mediaLayout = new { titleRow = MediaTitleRow.ActualHeight, titleHeight = TrackTitleText.ActualHeight, lineHeight = TrackTitleText.LineHeight, maxHeight = TrackTitleText.MaxHeight, bodyHeight = MediaCard.ActualHeight }
        };
        _ = Task.Run(() => { try { File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "diagnostic-summary.json"), JsonSerializer.Serialize(diagnostic, new JsonSerializerOptions { WriteIndented = true })); } catch { } });
    }

    public void RenderTest(string folder)
    {
        Directory.CreateDirectory(folder);
        var sample = new TelemetrySnapshot(DateTimeOffset.Now, Enumerable.Range(0, Environment.ProcessorCount).Select(i => (double)(18 + i * 7 % 65)).ToArray(), 32, 47, "15.0 GB/32.0 GB", 34, "5.4 GB/16.0 GB", 48, 12400, 480,
            new[] { new DiskSnapshot("C", 267, 953), new("D", 421, 1863), new("E", 1795, 1863), new("F", 449, 466), new("N", 2740, 5588) { Kind = "NAS" }, new("H", 188, 953) { Kind = "移动" }, new("I", 0, 0) { Kind = "移动", IsOnline = false, Status = "离线 · 未知" } }.OrderBy(d => d.Drive).ToArray(), TelemetrySource.LocalSensors) { GpuUsage = 24, CpuTemperature = 52, GpuPowerWatts = 86 };
        _quotaData["codex"] = new("codex", "Codex", "OpenAI", new("周", 78, DateTimeOffset.Now.AddDays(3)), new("5h", 64, DateTimeOffset.Now.AddHours(2)), "已同步", DateTimeOffset.Now);
        _weather = new(_settings.WeatherLocationName, 22, "多云", "东北风 2级", "63%", DateTimeOffset.Now, DateTimeOffset.Now);
        UpdateWeather(); UpdateClock(DateTimeOffset.Now); UpdateTelemetry(sample); UpdateQuotaWidgets();
        UpdateStatus(new SystemStatusSnapshot(DateTimeOffset.Now, 5.5, 5.0, 12.4 * 1024 * 1024, 3.1 * 1024 * 1024, 8, TimeSpan.FromMinutes(4572), new[]
        {
            new ProcessUsage("chrome", "Google Chrome", 6.2, 2_588_000_000, null), new ProcessUsage("dwm", "桌面窗口管理器", 3.8, 193_000_000, null),
            new ProcessUsage("Spotify", "Spotify", 1.9, 450_000_000, null), new ProcessUsage("Code", "Visual Studio Code", .7, 1_267_000_000, null),
            new ProcessUsage("CyberTelemetry", "CyberTelemetry", .4, 96_000_000, null)
        }, true, DateTimeOffset.Now));
        MainClock.Time = "18:42:06";
        for (var i = 0; i < 60; i++) { AddHistory(_download, 4200 + Math.Sin(i / 5d) * 3000 + (i % 13) * 500); AddHistory(_upload, 230 + Math.Cos(i / 4d) * 140 + i % 7 * 35); }
        DashboardCanvas.Measure(new Size(800, 1280)); DashboardCanvas.Arrange(new Rect(0, 0, 800, 1280)); DashboardCanvas.UpdateLayout();
        NetworkTrend.SetValues(_download.ToArray(), _upload.ToArray());
        DownloadScaleText.Text = NetworkTrendControl.AxisLabel(NetworkTrend.DownloadScale); UploadScaleText.Text = NetworkTrendControl.AxisLabel(NetworkTrend.UploadScale);
        SetRate(DownloadValueText, DownloadUnitText, 12400); SetRate(UploadValueText, UploadUnitText, 480);
        _lastMedia = new(true, "Spotify", "Midnight City", "M83", "Hurry Up, We're Dreaming", null, TimeSpan.FromSeconds(126), TimeSpan.FromSeconds(244), true, DateTimeOffset.Now);
        UpdateMedia(_lastMedia, DateTimeOffset.Now);
        Capture(Path.Combine(folder, "native-seven-disks.png"));
        UpdateTelemetry(sample with { Disks = sample.Disks.Take(3).ToArray() });
        UpdateMedia(_lastMedia, DateTimeOffset.Now);
        Capture(Path.Combine(folder, "native-three-disks.png"));
        UpdateTelemetry(sample with { Disks = sample.Disks.Take(4).ToArray() });
        Capture(Path.Combine(folder, "native-four-disks.png"));
        _lastMedia = _lastMedia with { SourceAppId = "msedge", Title = "冰蓝液态玻璃副屏 · 4K 视频与媒体封面排版测试", Artist = "", AlbumTitle = "" };
        UpdateMedia(_lastMedia, DateTimeOffset.Now);
        Capture(Path.Combine(folder, "native-browser-video.png"));
        UpdateTelemetry(sample);
        _lastMedia = _lastMedia with { Title = "这是一段较长的中文视频标题，用于确认七块盘同时显示时，第二行中文和英文 descenders 都完整可读" };
        UpdateMedia(_lastMedia, DateTimeOffset.Now);
        Capture(Path.Combine(folder, "native-seven-disks-video.png"));
        File.WriteAllText(Path.Combine(folder, "layout-checks.json"), JsonSerializer.Serialize(new
        {
            diskCount = _disks.Count, storageRows = DiskGrid.RowDefinitions.Count, storageColumns = DiskGrid.ColumnDefinitions.Count,
            titleRow = MediaTitleRow.ActualHeight, titleHeight = TrackTitleText.ActualHeight, lineHeight = TrackTitleText.LineHeight, bodyHeight = MediaCard.ActualHeight,
            twoLinesFit = MediaTitleRow.ActualHeight >= 2 * TrackTitleText.LineHeight && TrackTitleText.ActualHeight >= 2 * TrackTitleText.LineHeight,
            theme = "ice-glass", processRows = _processRows.Count(r => r.Row.Visibility == Visibility.Visible)
        }, new JsonSerializerOptions { WriteIndented = true }));
        foreach (var time in new[] { "00:00:00", "11:11:11", "23:59:58" })
        {
            MainClock.Time = time;
            Capture(Path.Combine(folder, "native-clock-" + time.Replace(":", "") + ".png"));
        }
        // 直接验证图表限长及缓慢缩放，防止以后重构又把采样点数和动画频率混用。
        var now = DateTimeOffset.Now;
        NetworkTrend.SetValues(Enumerable.Repeat(100d, 120).ToArray(), Enumerable.Repeat(10d, 120).ToArray());
        var cappedPoints = NetworkTrend.SampleCount;
        NetworkTrend.AddSample(now, 1000, 100);
        NetworkTrend.Advance(now);
        var scaleAfterRiseFrame = NetworkTrend.DownloadScale;
        NetworkTrend.Advance(now.AddSeconds(61));
        var scaleAfterFallFrame = NetworkTrend.DownloadScale;
        var networkPassed = cappedPoints == 60 && scaleAfterRiseFrame is > 116 and < 250 && scaleAfterFallFrame < scaleAfterRiseFrame && scaleAfterFallFrame > scaleAfterRiseFrame * .85;
        // 平移帧不得重建曲线：同一采样窗口内连续推进 10 帧，重建次数只能来自量程变化。
        NetworkTrend.SetValues(Enumerable.Repeat(500d, 60).ToArray(), Enumerable.Repeat(50d, 60).ToArray());
        var rebuildsBefore = NetworkTrend.CurveRebuilds; var start = DateTimeOffset.Now;
        for (var i = 1; i <= 10; i++) NetworkTrend.Advance(start.AddMilliseconds(i * 50));
        var transformOnly = NetworkTrend.CurveRebuilds - rebuildsBefore <= 1;
        File.WriteAllText(Path.Combine(folder, "network-render-checks.json"), JsonSerializer.Serialize(new
        {
            passed = networkPassed && transformOnly, maximumPoints = cappedPoints, scaleAfterRiseFrame, scaleAfterFallFrame, transformOnly,
            scaleRiseSeconds = NetworkTrendControl.ScaleRiseSeconds, scaleFallSeconds = NetworkTrendControl.ScaleFallSeconds
        }, new JsonSerializerOptions { WriteIndented = true }));
        if (!networkPassed) throw new InvalidOperationException("网络限长或慢速缩放回归检查失败");
        if (!transformOnly) throw new InvalidOperationException("网络图平移帧重建了曲线");
    }

    private void Capture(string path)
    {
        DashboardCanvas.Measure(new Size(800, 1280)); DashboardCanvas.Arrange(new Rect(0, 0, 800, 1280)); DashboardCanvas.UpdateLayout();
        var bitmap = new RenderTargetBitmap(800, 1280, 96, 96, PixelFormats.Pbgra32); bitmap.Render(DashboardCanvas);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path); encoder.Save(output);
    }

    private Brush FindBrush(string name) => (Brush)FindResource(name);
    private static void AddHistory(Queue<double> queue, double value) { queue.Enqueue(Math.Max(0, value)); while (queue.Count > 60) queue.Dequeue(); }
    private static string FormatDuration(int minutes) => minutes == 10080 ? "周" : minutes >= 1440 ? $"{minutes / 1440}d" : minutes >= 60 && minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes}m";
    private static bool IsBrowser(string source) => new[] { "msedge", "chrome", "firefox", "brave", "vivaldi", "opera" }.Any(s => source.Contains(s, StringComparison.OrdinalIgnoreCase));
    private static string FormatMediaSource(string source) => source.Contains("spotify", StringComparison.OrdinalIgnoreCase) ? "Spotify" : source.Contains("msedge", StringComparison.OrdinalIgnoreCase) ? "Edge 视频" : source.Contains("chrome", StringComparison.OrdinalIgnoreCase) ? "Chrome 视频" : source.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase) ? "网易云音乐" : source.Contains("qqmusic", StringComparison.OrdinalIgnoreCase) ? "QQ 音乐" : "媒体会话";
    private static string FormatMediaTime(TimeSpan time) => time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}" : $"{(int)time.TotalMinutes:00}:{time.Seconds:00}";
    private sealed record CoreWidget(Border Track, Border Fill, int[] Indices, bool Performance, double Height, string Label);
    private sealed record ProcessRow(Grid Row, Border Badge, TextBlock Letter, Image Icon, TextBlock Name, GradientBar Bar, TextBlock Percent, TextBlock Memory);
}
