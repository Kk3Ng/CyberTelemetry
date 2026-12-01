using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CyberTelemetry.Services;

public sealed record ProcessUsage(string Name, string DisplayName, double GpuPercent, long MemoryBytes, ImageSource? Icon);

public sealed record SystemStatusSnapshot(
    DateTimeOffset Timestamp,
    double? PerformanceCoreGhz,
    double? EfficiencyCoreGhz,
    double? DiskReadBytesPerSecond,
    double? DiskWriteBytesPerSecond,
    double? PingMilliseconds,
    TimeSpan Uptime,
    IReadOnlyList<ProcessUsage> Processes,
    bool GpuProcessCountersAvailable,
    DateTimeOffset ProcessesSampledAt);

// 低频系统状态：CPU 实时主频与磁盘吞吐每秒一次；进程 GPU 占用每 3 秒批量读取一次；延迟每 5 秒一次。
// 所有计数器只创建一次，失败时对应字段显示未知，不影响其他指标。
public sealed class SystemStatusCollector : IDisposable
{
    private const int ProcessQueryLimitedInformation = 0x1000;
    private readonly string _pingHost;
    private readonly Dictionary<string, (string Display, ImageSource? Icon)> _identity = new(StringComparer.OrdinalIgnoreCase);
    private readonly CpuFrequencySampler _cpuFrequency = new();
    private PerformanceCounter? _diskRead, _diskWrite;
    private PerformanceCounterCategory? _gpuEngine;
    private Dictionary<string, CounterSample> _previousGpu = new(StringComparer.Ordinal);
    private bool _countersCreated, _gpuCountersAvailable;
    private double? _read, _write, _ping;
    private IReadOnlyList<ProcessUsage> _processes = [];
    private DateTimeOffset _processesAt;
    private long _tick;
    private bool _pingInFlight;

    public SystemStatusCollector(string pingHost) => _pingHost = string.IsNullOrWhiteSpace(pingHost) ? "223.5.5.5" : pingHost.Trim();

    public TimeSpan LastProcessSampleDuration { get; private set; }

    public SystemStatusSnapshot Sample()
    {
        if (!_countersCreated) CreateCounters();
        _tick++;
        var (performanceGhz, efficiencyGhz) = _cpuFrequency.Sample();
        try { _read = _diskRead?.NextValue(); _write = _diskWrite?.NextValue(); }
        catch { _read = _write = null; }
        if (_tick % 3 == 1) SampleProcesses();
        if (_tick % 5 == 1 && !_pingInFlight) _ = PingAsync();
        return new(DateTimeOffset.Now, performanceGhz, efficiencyGhz, _read, _write, _ping, TimeSpan.FromMilliseconds(Environment.TickCount64), _processes, _gpuCountersAvailable, _processesAt);
    }

    public void Reset()
    {
        // 面板隐藏时清掉旧基线，恢复后重新建立，避免跨长时间的平均值。
        _cpuFrequency.Reset();
        _previousGpu.Clear();
    }

    private void CreateCounters()
    {
        _countersCreated = true;
        _diskRead = TryCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
        _diskWrite = TryCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
        try { _gpuEngine = PerformanceCounterCategory.Exists("GPU Engine") ? new PerformanceCounterCategory("GPU Engine") : null; }
        catch { _gpuEngine = null; }
    }

    private static PerformanceCounter? TryCounter(string category, string counter, string instance)
    {
        try { var value = new PerformanceCounter(category, counter, instance, true); value.NextValue(); return value; }
        catch { return null; }
    }

    private void SampleProcesses()
    {
        var watch = Stopwatch.StartNew();
        var gpuByPid = ReadGpuByPid();
        var byName = new Dictionary<string, (double Gpu, long Memory, int Pid)>(StringComparer.OrdinalIgnoreCase);
        Process[] all = [];
        try
        {
            all = Process.GetProcesses();
            foreach (var process in all)
            {
                int pid; string name; long memory;
                try { pid = process.Id; if (pid is 0 or 4) continue; name = process.ProcessName; memory = process.WorkingSet64; }
                catch { continue; }
                gpuByPid.TryGetValue(pid, out var gpu);
                byName.TryGetValue(name, out var current);
                var leadPid = current.Pid == 0 || gpu > 0 && current.Gpu <= 0 ? pid : current.Pid;
                byName[name] = (current.Gpu + gpu, current.Memory + memory, leadPid);
            }
        }
        catch { }
        finally { foreach (var process in all) process.Dispose(); }
        var top = byName
            .Where(p => !p.Key.Equals("Idle", StringComparison.OrdinalIgnoreCase) && !p.Key.Equals("Memory Compression", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => Math.Round(p.Value.Gpu, 1)).ThenByDescending(p => p.Value.Memory).Take(5)
            .Select(p => { var id = Identify(p.Key, p.Value.Pid); return new ProcessUsage(p.Key, id.Display, Math.Clamp(p.Value.Gpu, 0, 100), p.Value.Memory, id.Icon); })
            .ToArray();
        if (top.Length > 0) { _processes = top; _processesAt = DateTimeOffset.Now; }
        LastProcessSampleDuration = watch.Elapsed;
    }

    private Dictionary<int, double> ReadGpuByPid()
    {
        var result = new Dictionary<int, double>();
        if (_gpuEngine is null) { _gpuCountersAvailable = false; return result; }
        try
        {
            var data = _gpuEngine.ReadCategory();
            var utilization = data["Utilization Percentage"];
            if (utilization is null) { _gpuCountersAvailable = false; return result; }
            var next = new Dictionary<string, CounterSample>(utilization.Count, StringComparer.Ordinal);
            var perEngineType = new Dictionary<(int Pid, string Type), double>();
            foreach (InstanceData instance in utilization.Values)
            {
                var name = instance.InstanceName; var sample = instance.Sample;
                next[name] = sample;
                if (!_previousGpu.TryGetValue(name, out var previous)) continue;
                var value = CounterSample.Calculate(previous, sample);
                if (!(value > 0) || !float.IsFinite(value) || !TryParseInstance(name, out var pid, out var type)) continue;
                perEngineType.TryGetValue((pid, type), out var sum);
                perEngineType[(pid, type)] = sum + value;
            }
            _previousGpu = next;
            // 与任务管理器一致：同一进程取各引擎类型（3D / Copy / Video…）中最忙的一项。
            foreach (var pair in perEngineType)
                result[pair.Key.Pid] = Math.Max(result.GetValueOrDefault(pair.Key.Pid), pair.Value);
            _gpuCountersAvailable = true;
        }
        catch { _gpuCountersAvailable = false; }
        return result;
    }

    private static bool TryParseInstance(string name, out int pid, out string type)
    {
        pid = 0; type = "";
        if (!name.StartsWith("pid_", StringComparison.Ordinal)) return false;
        var end = name.IndexOf('_', 4);
        if (end < 0 || !int.TryParse(name.AsSpan(4, end - 4), out pid)) return false;
        var typeIndex = name.IndexOf("engtype_", StringComparison.Ordinal);
        type = typeIndex >= 0 ? name[(typeIndex + 8)..] : "";
        return true;
    }

    private (string Display, ImageSource? Icon) Identify(string name, int pid)
    {
        if (_identity.TryGetValue(name, out var known)) return known;
        string display = name; ImageSource? icon = null;
        try
        {
            var path = ImagePath(pid);
            if (path is not null)
            {
                var description = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
                if (!string.IsNullOrWhiteSpace(description) && description.Length <= 28) display = description;
                using var extracted = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (extracted is not null)
                {
                    var source = Imaging.CreateBitmapSourceFromHIcon(extracted.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
                    source.Freeze(); icon = source;
                }
            }
        }
        catch { }
        if (_identity.Count > 256) _identity.Clear();
        return _identity[name] = (display, icon);
    }

    private static string? ImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var builder = new StringBuilder(1024); var size = builder.Capacity;
            return QueryFullProcessImageName(handle, 0, builder, ref size) ? builder.ToString() : null;
        }
        finally { CloseHandle(handle); }
    }

    private async Task PingAsync()
    {
        _pingInFlight = true;
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(_pingHost, 1000).ConfigureAwait(false);
            _ping = reply.Status == IPStatus.Success ? reply.RoundtripTime : null;
        }
        catch { _ping = null; }
        finally { _pingInFlight = false; }
    }

    public void Dispose()
    {
        _diskRead?.Dispose(); _diskWrite?.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
}
