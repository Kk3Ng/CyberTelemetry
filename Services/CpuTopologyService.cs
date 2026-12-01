using System.Runtime.InteropServices;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public static class CpuTopologyService
{
    public static IReadOnlyList<CpuCoreDescriptor> Read(int expectedProcessorCount)
    {
        try
        {
            var entries = ReadCpuSets();
            if (entries.Count != expectedProcessorCount || entries.Select(entry => entry.EfficiencyClass).Distinct().Count() < 2)
            {
                return CreateFallback(expectedProcessorCount);
            }

            var groupOffsets = new Dictionary<ushort, int>();
            var offset = 0;
            foreach (var group in entries.GroupBy(entry => entry.Group).OrderBy(group => group.Key))
            {
                groupOffsets[group.Key] = offset;
                offset += group.Count();
            }

            var performanceClass = entries.Max(entry => entry.EfficiencyClass);
            var result = new List<CpuCoreDescriptor>(entries.Count);
            AddCoreGroup(result, entries, groupOffsets, performanceClass, true, "P");
            AddCoreGroup(result, entries, groupOffsets, performanceClass, false, "E");
            return result;
        }
        catch
        {
            return CreateFallback(expectedProcessorCount);
        }
    }

    private static void AddCoreGroup(
        ICollection<CpuCoreDescriptor> target,
        IReadOnlyList<CpuSetEntry> entries,
        IReadOnlyDictionary<ushort, int> groupOffsets,
        byte performanceClass,
        bool performanceCore,
        string prefix)
    {
        var physicalCores = entries
            .Where(entry => (entry.EfficiencyClass == performanceClass) == performanceCore)
            .GroupBy(entry => (entry.Group, entry.CoreIndex))
            .OrderBy(group => group.Key.Group)
            .ThenBy(group => group.Key.CoreIndex)
            .ToArray();

        for (var coreOrdinal = 0; coreOrdinal < physicalCores.Length; coreOrdinal++)
        {
            var threads = physicalCores[coreOrdinal]
                .OrderBy(entry => entry.LogicalProcessorIndex)
                .ToArray();

            for (var threadOrdinal = 0; threadOrdinal < threads.Length; threadOrdinal++)
            {
                var entry = threads[threadOrdinal];
                var label = threads.Length == 1
                    ? $"{prefix}{coreOrdinal}"
                    : $"{prefix}{coreOrdinal}.{threadOrdinal}";
                target.Add(new CpuCoreDescriptor(
                    groupOffsets[entry.Group] + entry.LogicalProcessorIndex,
                    entry.CoreIndex,
                    performanceCore,
                    label));
            }
        }
    }

    private static IReadOnlyList<CpuCoreDescriptor> CreateFallback(int count) =>
        Enumerable.Range(0, count)
            .Select(index => new CpuCoreDescriptor(index, index, true, $"C{index}"))
            .ToArray();

    private static IReadOnlyList<CpuSetEntry> ReadCpuSets()
    {
        GetSystemCpuSetInformation(nint.Zero, 0, out var requiredLength, nint.Zero, 0);
        if (requiredLength == 0)
        {
            return [];
        }

        var buffer = Marshal.AllocHGlobal((int)requiredLength);
        try
        {
            if (!GetSystemCpuSetInformation(buffer, requiredLength, out var returnedLength, nint.Zero, 0))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            var entries = new List<CpuSetEntry>();
            var offset = 0;
            while (offset + 20 <= returnedLength)
            {
                var current = nint.Add(buffer, offset);
                var size = (uint)Marshal.ReadInt32(current, 0);
                var type = Marshal.ReadInt32(current, 4);
                if (size == 0)
                {
                    break;
                }

                if (type == 0)
                {
                    entries.Add(new CpuSetEntry(
                        (ushort)Marshal.ReadInt16(current, 12),
                        Marshal.ReadByte(current, 14),
                        Marshal.ReadByte(current, 15),
                        Marshal.ReadByte(current, 18)));
                }

                offset += (int)size;
            }

            return entries;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private sealed record CpuSetEntry(
        ushort Group,
        byte LogicalProcessorIndex,
        byte CoreIndex,
        byte EfficiencyClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemCpuSetInformation(
        nint information,
        uint bufferLength,
        out uint returnedLength,
        nint process,
        uint flags);
}
