using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public sealed class LocalTelemetryCollector
{
    private const int SystemProcessorPerformanceInformation = 8;
    private IReadOnlyList<ProcessorTimes>? _previousProcessorTimes;
    private NetworkTotals? _previousNetworkTotals;
    private DateTimeOffset _nextGpuRefresh = DateTimeOffset.MinValue;
    private GpuSample? _lastGpuSample;
    private IReadOnlyList<double> _lastCpuPerCore = Array.Empty<double>();
    private MemorySample? _lastMemorySample;
    private readonly DiskSpaceCollector _diskCollector;
    private readonly CpuTemperatureReader _cpuTemperatureReader;

    public LocalTelemetryCollector(string pinnedNetworkDrive = "N", string? cpuTemperatureBridgePath = null)
    {
        _diskCollector = new DiskSpaceCollector(pinnedNetworkDrive);
        _cpuTemperatureReader = new(cpuTemperatureBridgePath);
    }

    public void InvalidateDisks() => _diskCollector.Invalidate();

    public async Task<TelemetrySnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var timestamp = DateTimeOffset.Now;
        var cpuPerCore = await ReadCpuPerCoreAsync(cancellationToken);
        var memory = ReadMemorySafely();
        var disks = _diskCollector.Read(timestamp);
        var network = ReadNetworkSafely(timestamp);
        var gpu = await ReadGpuSafelyAsync(timestamp, cancellationToken);

        if (cpuPerCore.Count == 0 || memory is null)
        {
            throw new InvalidOperationException("本机硬件采集没有返回 CPU 或内存数据。");
        }

        return new TelemetrySnapshot(
            timestamp,
            cpuPerCore,
            cpuPerCore.Average(),
            memory.Percent,
            memory.Capacity,
            gpu?.MemoryPercent ?? 0,
            gpu?.MemoryCapacity ?? "--",
            gpu?.Temperature,
            network.DownloadKilobytesPerSecond,
            network.UploadKilobytesPerSecond,
            disks,
            TelemetrySource.LocalSensors)
        {
            GpuUsage = gpu?.Usage,
            GpuPowerWatts = gpu?.PowerWatts,
            CpuTemperature = _cpuTemperatureReader.Read(timestamp)
        };
    }

    private async Task<IReadOnlyList<double>> ReadCpuPerCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var current = ReadProcessorTimes();
            if (_previousProcessorTimes is null || _previousProcessorTimes.Count != current.Count)
            {
                _previousProcessorTimes = current;
                await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
                current = ReadProcessorTimes();
            }

            var values = CalculateCpuUsage(_previousProcessorTimes, current);
            _previousProcessorTimes = current;
            if (values.Count > 0)
            {
                _lastCpuPerCore = values;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        return _lastCpuPerCore;
    }

    private MemorySample? ReadMemorySafely()
    {
        try
        {
            var status = new MemoryStatusEx
            {
                Length = (uint)Marshal.SizeOf<MemoryStatusEx>()
            };
            if (!GlobalMemoryStatusEx(ref status) || status.TotalPhysical == 0)
            {
                return _lastMemorySample;
            }

            var usedBytes = status.TotalPhysical - status.AvailablePhysical;
            var usedGb = usedBytes / 1024d / 1024d / 1024d;
            var totalGb = status.TotalPhysical / 1024d / 1024d / 1024d;
            _lastMemorySample = new MemorySample(
                Math.Clamp(status.MemoryLoad, 0, 100),
                string.Create(CultureInfo.InvariantCulture, $"{usedGb:0.0} GB/{totalGb:0.0} GB"));
        }
        catch
        {
        }

        return _lastMemorySample;
    }

    private NetworkSample ReadNetworkSafely(DateTimeOffset timestamp)
    {
        try
        {
            var totals = ReadNetworkTotals(timestamp);
            if (_previousNetworkTotals is null)
            {
                _previousNetworkTotals = totals;
                return new NetworkSample(0, 0);
            }

            var elapsedSeconds = (totals.Timestamp - _previousNetworkTotals.Timestamp).TotalSeconds;
            var receivedDelta = Math.Max(0, totals.ReceivedBytes - _previousNetworkTotals.ReceivedBytes);
            var sentDelta = Math.Max(0, totals.SentBytes - _previousNetworkTotals.SentBytes);
            _previousNetworkTotals = totals;
            if (elapsedSeconds <= 0)
            {
                return new NetworkSample(0, 0);
            }

            return new NetworkSample(
                receivedDelta / elapsedSeconds / 1024d,
                sentDelta / elapsedSeconds / 1024d);
        }
        catch
        {
            return new NetworkSample(0, 0);
        }
    }

    private async Task<GpuSample?> ReadGpuSafelyAsync(
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        if (timestamp < _nextGpuRefresh)
        {
            return FreshGpuSample(timestamp);
        }

        _nextGpuRefresh = timestamp.AddSeconds(3);
        try
        {
            var sample = await QueryNvidiaGpuAsync(cancellationToken);
            if (sample is not null)
            {
                _lastGpuSample = sample with { Timestamp = timestamp };
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
        }

        return FreshGpuSample(timestamp);
    }

    private GpuSample? FreshGpuSample(DateTimeOffset timestamp) =>
        _lastGpuSample is not null && timestamp - _lastGpuSample.Timestamp <= TimeSpan.FromSeconds(10)
            ? _lastGpuSample
            : null;

    private static async Task<GpuSample?> QueryNvidiaGpuAsync(CancellationToken cancellationToken)
    {
        var executable = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32",
            "nvidia-smi.exe");
        if (!File.Exists(executable))
        {
            executable = "nvidia-smi.exe";
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        startInfo.ArgumentList.Add("--query-gpu=utilization.gpu,memory.used,memory.total,temperature.gpu,power.draw");
        startInfo.ArgumentList.Add("--format=csv,noheader,nounits");

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return null;
        }

        var outputTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            return null;
        }

        if (process.ExitCode != 0)
        {
            return null;
        }

        var firstLine = (await outputTask).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var columns = firstLine?.Split(',', StringSplitOptions.TrimEntries);
        if (columns is null || columns.Length < 4 ||
            !double.TryParse(columns[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var utilization) ||
            !double.TryParse(columns[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var usedMb) ||
            !double.TryParse(columns[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var totalMb) ||
            !double.TryParse(columns[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var temperature) ||
            totalMb <= 0)
        {
            return null;
        }

        var usedGb = usedMb / 1024d;
        var totalGb = totalMb / 1024d;
        return new GpuSample(
            Math.Clamp(utilization, 0, 100),
            Math.Clamp(usedMb / totalMb * 100, 0, 100),
            string.Create(CultureInfo.InvariantCulture, $"{usedGb:0.0} GB/{totalGb:0.0} GB"),
            temperature,
            DateTimeOffset.Now)
        {
            // power.draw 在部分显卡上为 [N/A]，此时保持未知，不显示伪造的 0 W。
            PowerWatts = columns.Length > 4 && double.TryParse(columns[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var watts) && watts > 0 ? watts : null
        };
    }

    private static IReadOnlyList<ProcessorTimes> ReadProcessorTimes()
    {
        var structureSize = Marshal.SizeOf<ProcessorPerformanceInformation>();
        var expectedCount = Environment.ProcessorCount;
        var bufferLength = checked(structureSize * expectedCount);
        var buffer = Marshal.AllocHGlobal(bufferLength);
        try
        {
            var status = NtQuerySystemInformation(
                SystemProcessorPerformanceInformation,
                buffer,
                bufferLength,
                out var returnedLength);
            if (status < 0 || returnedLength < structureSize)
            {
                throw new InvalidOperationException($"读取处理器性能信息失败：0x{status:X8}");
            }

            var count = Math.Min(expectedCount, returnedLength / structureSize);
            var result = new ProcessorTimes[count];
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<ProcessorPerformanceInformation>(
                    IntPtr.Add(buffer, index * structureSize));
                result[index] = new ProcessorTimes(item.IdleTime, item.KernelTime, item.UserTime);
            }

            return result;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static IReadOnlyList<double> CalculateCpuUsage(
        IReadOnlyList<ProcessorTimes> previous,
        IReadOnlyList<ProcessorTimes> current)
    {
        var count = Math.Min(previous.Count, current.Count);
        var result = new double[count];
        for (var index = 0; index < count; index++)
        {
            var kernelDelta = current[index].KernelTime - previous[index].KernelTime;
            var userDelta = current[index].UserTime - previous[index].UserTime;
            var idleDelta = current[index].IdleTime - previous[index].IdleTime;
            var totalDelta = kernelDelta + userDelta;
            result[index] = totalDelta <= 0
                ? 0
                : Math.Clamp((totalDelta - idleDelta) * 100d / totalDelta, 0, 100);
        }

        return result;
    }

    private static NetworkTotals ReadNetworkTotals(DateTimeOffset timestamp)
    {
        long receivedBytes = 0;
        long sentBytes = 0;
        foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (networkInterface.OperationalStatus != OperationalStatus.Up ||
                networkInterface.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                continue;
            }

            var statistics = networkInterface.GetIPStatistics();
            receivedBytes += Math.Max(0, statistics.BytesReceived);
            sentBytes += Math.Max(0, statistics.BytesSent);
        }

        return new NetworkTotals(receivedBytes, sentBytes, timestamp);
    }

    private sealed record ProcessorTimes(long IdleTime, long KernelTime, long UserTime);
    private sealed record MemorySample(double Percent, string Capacity);
    private sealed record NetworkTotals(long ReceivedBytes, long SentBytes, DateTimeOffset Timestamp);
    private sealed record NetworkSample(double DownloadKilobytesPerSecond, double UploadKilobytesPerSecond);
    private sealed record GpuSample(
        double Usage,
        double MemoryPercent,
        string MemoryCapacity,
        double Temperature,
        DateTimeOffset Timestamp)
    {
        public double? PowerWatts { get; init; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPerformanceInformation
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        nint systemInformation,
        int systemInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}
