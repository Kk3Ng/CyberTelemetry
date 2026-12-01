using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CyberTelemetry.Services;

internal sealed class CpuFrequencySampler
{
    private readonly PerformanceCounterCategory _category = new("Processor Information");
    private readonly CoreReference[] _cores = ReadReferences();
    private Dictionary<string, CounterSample> _previous = new(StringComparer.Ordinal);

    public (double? Performance, double? Efficiency) Sample()
    {
        if (_cores.Length == 0) return (null, null);
        try
        {
            var data = _category.ReadCategory()["% Processor Performance"];
            var next = new Dictionary<string, CounterSample>(_cores.Length, StringComparer.Ordinal);
            double? performance = null, efficiency = null;
            foreach (var core in _cores)
            {
                if (data?[core.Instance] is not { } value) continue;
                var sample = value.Sample;
                next.Add(core.Instance, sample);
                if (!_previous.TryGetValue(core.Instance, out var previous)) continue;
                var ghz = EstimateGhz(core.ReferenceMhz, CounterSample.Calculate(previous, sample));
                if (ghz is not { } frequency) continue;
                if (core.IsPerformanceCore)
                    performance = Math.Max(performance ?? 0, frequency);
                else
                    efficiency = Math.Max(efficiency ?? 0, frequency);
            }
            _previous = next;
            return (performance, efficiency);
        }
        catch
        {
            Reset();
            return (null, null);
        }
    }

    public void Reset() => _previous.Clear();

    internal static double? EstimateGhz(uint referenceMhz, double performancePercent)
    {
        // 每个逻辑处理器的参考频率对应 100%，睿频时性能计数器可超过 100%。
        var ghz = referenceMhz * performancePercent / 100_000;
        return ghz is > 0 and < 10 ? ghz : null;
    }

    private static CoreReference[] ReadReferences()
    {
        try
        {
            // 单处理器组中，电源信息编号和性能计数器实例 0,n 一一对应。
            if (GetActiveProcessorGroupCount() != 1 || GetActiveProcessorCount(0) != Environment.ProcessorCount) return [];
            var topology = CpuTopologyService.Read(Environment.ProcessorCount);
            var data = new ProcessorPowerInformation[Environment.ProcessorCount];
            if (CallNtPowerInformation(11, nint.Zero, 0, data, (uint)(data.Length * Marshal.SizeOf<ProcessorPowerInformation>())) != 0) return [];
            var mhzByIndex = data.Where(core => core.MaxMhz is > 0 and < 10_000)
                .ToDictionary(core => (int)core.Number, core => core.MaxMhz);
            return topology.Where(core => mhzByIndex.ContainsKey(core.LogicalIndex))
                .Select(core => new CoreReference($"0,{core.LogicalIndex}", mhzByIndex[core.LogicalIndex], core.IsPerformanceCore))
                .ToArray();
        }
        catch { return []; }
    }

    private sealed record CoreReference(string Instance, uint ReferenceMhz, bool IsPerformanceCore);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPowerInformation
    {
        public uint Number, MaxMhz, CurrentMhz, MhzLimit, MaxIdleState, CurrentIdleState;
    }

    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, nint input, uint inputLength,
        [Out] ProcessorPowerInformation[] output, uint outputLength);

    [DllImport("kernel32.dll")] private static extern ushort GetActiveProcessorGroupCount();
    [DllImport("kernel32.dll")] private static extern uint GetActiveProcessorCount(ushort groupNumber);
}
