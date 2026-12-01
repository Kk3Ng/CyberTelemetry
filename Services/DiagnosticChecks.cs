using System.IO;
using System.Text.Json;
using CyberTelemetry.Configuration;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public static class DiagnosticChecks
{
    public static async Task RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var checks = new List<object>();
        void Check(string name, bool passed) { checks.Add(new { name, passed }); if (!passed) throw new InvalidOperationException("检查失败：" + name); }
        var now = DateTimeOffset.Now;
        var codex = MainWindow.ConvertCodex(new(null, new(23, 10080, now.AddDays(3)), new(46, 300, now.AddHours(2)), null, now));
        Check("Codex 周/5h 按真实时长分类", codex.Weekly.RemainingPercent == 77 && codex.Session.RemainingPercent == 54);
        var weeklyOnly = MainWindow.ConvertCodex(new(null, new(23, 10080, now.AddDays(3)), new(46, 300, now.AddHours(2), "Spark"), null, now));
        Check("不把 Spark 当作 5h", weeklyOnly.Session.RemainingPercent is null);
        var shortOnly = MainWindow.ConvertCodex(new(null, new(10, 15, now.AddMinutes(10)), null, null, now));
        Check("15 分钟窗口不误标为 5h", shortOnly.Session.Label == "15m" && shortOnly.Weekly.RemainingPercent is null);
        var network = new NetworkTrafficSampler();
        var networkSamples = new List<NetworkTrafficSample>();
        for (var i = 0; i < 6; i++)
        {
            if (network.Read() is { } sample) networkSamples.Add(sample);
            await Task.Delay(1000);
        }
        Check("网速独立 1 秒采集", networkSamples.Count == 5 && networkSamples.Zip(networkSamples.Skip(1)).All(pair => (pair.Second.Timestamp - pair.First.Timestamp).TotalMilliseconds >= 900));
        Check("网速数据合法", networkSamples.All(s => double.IsFinite(s.Download) && double.IsFinite(s.Upload) && s.Download >= 0 && s.Upload >= 0));
        var settings = PanelSettings.Load();
        var collector = new LocalTelemetryCollector(settings.PinnedNetworkDrive, settings.CpuTemperatureBridgePath);
        TelemetrySnapshot? telemetry = null;
        for (var i = 0; i < 5; i++) { telemetry = await collector.ReadAsync(CancellationToken.None); await Task.Delay(750); }
        Check("CPU/内存真实数据", telemetry!.CpuPerCore.Count > 0 && telemetry.MemoryPercent > 0);
        using var statusCollector = new SystemStatusCollector(settings.PingHost);
        SystemStatusSnapshot? status = null;
        for (var i = 0; i < 5; i++) { status = statusCollector.Sample(); await Task.Delay(1000); }
        status = statusCollector.Sample();
        Check("进程 Top 5 有真实数据", status.Processes.Count > 0 && status.Processes.All(p => p.GpuPercent is >= 0 and <= 100 && p.MemoryBytes > 0));
        Check("系统运行时间合法", status.Uptime > TimeSpan.Zero);
        Check("P/E 核参考频率分别换算",
            CpuFrequencySampler.EstimateGhz(3700, 148) is > 5.47 and < 5.48
            && CpuFrequencySampler.EstimateGhz(3200, 156) is > 4.99 and < 5
            && CpuFrequencySampler.EstimateGhz(3700, 0) is null);
        var output = new
        {
            checks, hardware = new { cpu = telemetry.CpuAverage, cpuCores = telemetry.CpuPerCore.Count, gpu = telemetry.GpuUsage, memory = telemetry.MemoryPercent, cpuTemperature = telemetry.CpuTemperature, disks = telemetry.Disks },
            status = new { pCoreGhz = status.PerformanceCoreGhz, eCoreGhz = status.EfficiencyCoreGhz, diskRead = status.DiskReadBytesPerSecond, diskWrite = status.DiskWriteBytesPerSecond, pingMs = status.PingMilliseconds, gpuProcessCounters = status.GpuProcessCountersAvailable, processSampleMs = statusCollector.LastProcessSampleDuration.TotalMilliseconds, processes = status.Processes.Select(p => new { p.Name, p.DisplayName, p.GpuPercent, p.MemoryBytes, hasIcon = p.Icon is not null }) }, gpuPowerWatts = telemetry.GpuPowerWatts,
            network = new { samples = networkSamples.Count, averageIntervalMilliseconds = networkSamples.Count > 1 ? (networkSamples[^1].Timestamp - networkSamples[0].Timestamp).TotalMilliseconds / (networkSamples.Count - 1) : 0 }
        };
        File.WriteAllText(Path.Combine(folder, "data-checks.json"), JsonSerializer.Serialize(output, new JsonSerializerOptions { WriteIndented = true }));
    }
}
