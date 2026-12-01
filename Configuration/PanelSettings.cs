using System.IO;
using System.Text.Json;
using CyberTelemetry.Services;

namespace CyberTelemetry.Configuration;

public sealed class PanelSettings
{
    public string TargetDisplayDevice { get; set; } = @"\\.\DISPLAY2";
    public int TargetDisplayWidth { get; set; } = 800;
    public int TargetDisplayHeight { get; set; } = 1280;
    public bool AlwaysOnTop { get; set; } = false;
    public bool SoftwareRendering { get; set; } = false;
    public string PerformanceEndpoint { get; set; } = "http://127.0.0.1:5000/performance";
    public int PerformanceRefreshMilliseconds { get; set; } = 1000;
    public bool EnableCodexQuota { get; set; } = false;
    public bool SaveLocalDiagnostics { get; set; } = false;
    public int CodexRefreshMinutes { get; set; } = 5;
    public string CodexExecutable { get; set; } = string.Empty;
    public string WeatherCityCode { get; set; } = "101010100";
    public string WeatherLocationName { get; set; } = "北京";
    public int WeatherRefreshMinutes { get; set; } = 10;
    public string PinnedNetworkDrive { get; set; } = "N";
    public int MaximumDisks { get; set; } = 7;
    public string PingHost { get; set; } = "223.5.5.5";
    public string CpuTemperatureBridgePath { get; set; } = CpuTemperatureReader.DefaultSnapshotPath;
    public List<QuotaSourceSettings> QuotaSources { get; set; } =
    [
        new() { Id = "codex", Name = "Codex", Provider = "codex", Origin = "OpenAI" },
    ];

    public void Save()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "panelsettings.json");
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        }));
        File.Move(temporaryPath, path, overwrite: true);
    }

    public static PanelSettings Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "panelsettings.json");
        if (!File.Exists(path))
        {
            return new PanelSettings();
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<PanelSettings>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            }) ?? new PanelSettings();
        }
        catch
        {
            return new PanelSettings();
        }
    }
}

public sealed class QuotaSourceSettings
{
    public string Id { get; set; } = "custom-" + Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "自定义来源";
    public string Provider { get; set; } = "custom";
    public string Origin { get; set; } = "自定义";
    public bool Enabled { get; set; } = true;
    public string WeeklyLabel { get; set; } = "周";
    public string SessionLabel { get; set; } = "5h";
    public double? WeeklyRemainingPercent { get; set; }
    public double? SessionRemainingPercent { get; set; }
    public DateTimeOffset? WeeklyResetsAt { get; set; }
    public DateTimeOffset? SessionResetsAt { get; set; }
}
