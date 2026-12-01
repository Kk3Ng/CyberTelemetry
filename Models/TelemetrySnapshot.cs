namespace CyberTelemetry.Models;

public enum TelemetrySource
{
    PerformanceService,
    LocalSensors
}

public sealed record DiskSnapshot(string Drive, double UsedGb, double TotalGb)
{
    public double UsedPercent => TotalGb <= 0 ? 0 : Math.Clamp(UsedGb / TotalGb * 100, 0, 100);
    public string Kind { get; init; } = string.Empty;
    public bool IsOnline { get; init; } = true;
    public string Status { get; init; } = string.Empty;
}

public sealed record TelemetrySnapshot(
    DateTimeOffset Timestamp,
    IReadOnlyList<double> CpuPerCore,
    double CpuAverage,
    double MemoryPercent,
    string MemoryCapacity,
    double VramPercent,
    string VramCapacity,
    double? GpuTemperature,
    double DownloadKilobytesPerSecond,
    double UploadKilobytesPerSecond,
    IReadOnlyList<DiskSnapshot> Disks,
    TelemetrySource Source)
{
    public double? GpuUsage { get; init; }
    public double? CpuTemperature { get; init; }
    public double? GpuPowerWatts { get; init; }
}
