using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public sealed class PerformanceMonitorClient : IDisposable
{
    private static readonly Regex CapacityPattern = new(
        @"(?<used>[\d.]+)\s*GB\s*/\s*(?<total>[\d.]+)\s*GB",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _httpClient;
    private readonly string _endpoint;

    public PerformanceMonitorClient(string endpoint)
    {
        _endpoint = endpoint;
        _httpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(3)
        };
    }

    public async Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(_endpoint, cancellationToken);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

        var root = document.RootElement;
        var psutil = root.GetProperty("psutil");
        var cores = ReadNumberArray(psutil, "cpu_percore");
        var cpuAverage = cores.Count == 0 ? 0 : cores.Average();
        var timestamp = ReadUnixTimestamp(root, "timestamp")
            ?? throw new InvalidDataException("性能接口缺少有效时间戳。");
        var memoryPercent = ReadDouble(psutil, "memory");
        var memoryCapacity = NormalizeMemoryCapacity(ReadString(psutil, "memory_gb"));

        var disks = new List<DiskSnapshot>();
        foreach (var drive in new[] { "c", "d", "e", "f" })
        {
            var capacity = ReadString(psutil, $"{drive}_disk");
            var disk = ParseDisk(drive.ToUpperInvariant(), capacity);
            if (disk is not null)
            {
                disks.Add(disk);
            }
        }

        var snapshot = new TelemetrySnapshot(
            timestamp,
            cores,
            cpuAverage,
            memoryPercent,
            memoryCapacity,
            ReadDouble(psutil, "vram_usage"),
            ReadString(psutil, "vram_gb") ?? "--",
            ReadNullableDouble(psutil, "gpu_temp"),
            ReadDouble(psutil, "download_speed"),
            ReadDouble(psutil, "upload_speed"),
            disks,
            TelemetrySource.PerformanceService);

        ValidateSnapshot(snapshot);
        return snapshot;
    }

    public void Dispose() => _httpClient.Dispose();

    private static IReadOnlyList<double> ReadNumberArray(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<double>();
        }

        var values = new List<double>();
        foreach (var item in element.EnumerateArray())
        {
            if (item.TryGetDouble(out var value))
            {
                values.Add(Math.Clamp(value, 0, 100));
            }
        }

        return values;
    }

    private static double ReadDouble(JsonElement parent, string name)
        => ReadNullableDouble(parent, name) ?? 0;

    private static double? ReadNullableDouble(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element))
        {
            return null;
        }

        if (element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var number))
        {
            return number;
        }

        if (element.ValueKind == JsonValueKind.String &&
            double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            return number;
        }

        return null;
    }

    private static string? ReadString(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var element))
        {
            return null;
        }

        return element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString();
    }

    private static DateTimeOffset? ReadUnixTimestamp(JsonElement parent, string name)
    {
        var seconds = ReadNullableDouble(parent, name);
        return seconds is null ? null : DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds.Value * 1000));
    }

    private static DiskSnapshot? ParseDisk(string drive, string? capacity)
    {
        if (string.IsNullOrWhiteSpace(capacity))
        {
            return null;
        }

        var match = CapacityPattern.Match(capacity);
        if (!match.Success ||
            !double.TryParse(match.Groups["used"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var used) ||
            !double.TryParse(match.Groups["total"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var total))
        {
            return null;
        }

        return new DiskSnapshot(drive, used, total);
    }

    private static string NormalizeMemoryCapacity(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "--";
        }

        return value.Contains("GB", StringComparison.OrdinalIgnoreCase)
            ? value
            : $"{value} GB USED";
    }

    private static void ValidateSnapshot(TelemetrySnapshot snapshot)
    {
        var age = DateTimeOffset.Now - snapshot.Timestamp;
        var hasExpectedCores = snapshot.CpuPerCore.Count == Environment.ProcessorCount;
        var hasMemory = snapshot.MemoryPercent > 0 &&
                        !string.Equals(snapshot.MemoryCapacity, "--", StringComparison.Ordinal);
        var hasDisk = snapshot.Disks.Count > 0;
        var isFresh = age >= TimeSpan.FromSeconds(-5) && age <= TimeSpan.FromSeconds(10);
        var valuesAreFinite = snapshot.CpuPerCore.All(double.IsFinite) &&
                              double.IsFinite(snapshot.MemoryPercent) &&
                              double.IsFinite(snapshot.VramPercent) &&
                              double.IsFinite(snapshot.DownloadKilobytesPerSecond) &&
                              double.IsFinite(snapshot.UploadKilobytesPerSecond);

        if (!hasExpectedCores || !hasMemory || !hasDisk || !isFresh || !valuesAreFinite)
        {
            throw new InvalidDataException("性能接口返回了不完整、过期或伪正常的空数据。");
        }
    }
}
