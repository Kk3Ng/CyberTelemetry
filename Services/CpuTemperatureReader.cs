using System.Runtime.InteropServices;
using System.IO;
using System.Text.Json;

namespace CyberTelemetry.Services;

public sealed class CpuTemperatureReader
{
    public static readonly string DefaultSnapshotPath = Path.Combine(AppContext.BaseDirectory, "cpu-temperature.json");
    private Task<double?>? _pending;
    private DateTimeOffset _nextRead;
    private DateTimeOffset _receivedAt;
    private double? _lastValue;
    private readonly string _bridgePath;

    public CpuTemperatureReader(string? bridgePath = null)
    {
        _bridgePath = bridgePath ?? DefaultSnapshotPath;
    }

    public double? Read(DateTimeOffset now)
    {
        try
        {
            if (File.Exists(_bridgePath))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(_bridgePath));
                var root = document.RootElement;
                if (root.TryGetProperty("timestamp", out var time) && DateTimeOffset.TryParse(time.GetString(), out var received)
                    && now - received <= TimeSpan.FromSeconds(20) && received <= now.AddSeconds(5)
                    && root.TryGetProperty("temperature", out var temperature) && temperature.ValueKind == JsonValueKind.Number
                    && temperature.TryGetDouble(out var value) && double.IsFinite(value) && value is > 0 and < 125)
                    return value;
            }
        }
        catch { }
        if (_pending is { IsCompleted: true })
        {
            try { _lastValue = _pending.GetAwaiter().GetResult(); }
            catch { _lastValue = null; }
            _receivedAt = now;
            _nextRead = now.AddSeconds(_lastValue is null ? 60 : 5);
            _pending = null;
        }
        if (_pending is null && now >= _nextRead)
            _pending = Task.Run(ReadExistingSensor);
        return now - _receivedAt <= TimeSpan.FromSeconds(30) ? _lastValue : null;
    }

    private static double? ReadExistingSensor()
    {
        foreach (var sensorNamespace in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
        {
            object? locator = null;
            object? services = null;
            object? rows = null;
            try
            {
                var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
                if (locatorType is null) continue;
                locator = Activator.CreateInstance(locatorType);
                dynamic bridge = locator!;
                services = bridge.ConnectServer(".", sensorNamespace);
                dynamic query = services;
                rows = query.ExecQuery("SELECT Name, Value FROM Sensor WHERE SensorType='Temperature'");
                var temperatures = new List<(string Name, double Value)>();
                foreach (dynamic row in (dynamic)rows)
                {
                    try
                    {
                        string name = Convert.ToString(row.Properties_.Item("Name").Value) ?? string.Empty;
                        double value = Convert.ToDouble(row.Properties_.Item("Value").Value);
                        if (value is > 0 and < 125 &&
                            (name.Contains("CPU", StringComparison.OrdinalIgnoreCase) ||
                             name.Contains("Core Max", StringComparison.OrdinalIgnoreCase)))
                            temperatures.Add((name, value));
                    }
                    finally { Release(row); }
                }
                var package = temperatures.FirstOrDefault(t => t.Name.Contains("Package", StringComparison.OrdinalIgnoreCase));
                if (package.Value > 0) return package.Value;
                if (temperatures.Count > 0) return temperatures.Max(t => t.Value);
            }
            catch { }
            finally { Release(rows); Release(services); Release(locator); }
        }
        return null;
    }

    private static void Release(object? value)
    {
        try { if (value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
        catch { }
    }
}
