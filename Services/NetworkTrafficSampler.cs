using System.Diagnostics;
using System.Net.NetworkInformation;

namespace CyberTelemetry.Services;

public sealed record NetworkTrafficSample(DateTimeOffset Timestamp, double Download, double Upload);

// 独立采集网卡计数器，不等待 GPU、磁盘或其他硬件查询。
public sealed class NetworkTrafficSampler
{
    private NetworkInterface[] _interfaces = [];
    private Totals? _previous;
    private DateTimeOffset _nextInventory;
    private string _inventory = "";

    public void Reset() => _previous = null;

    public NetworkTrafficSample? Read()
    {
        var now = DateTimeOffset.Now;
        try
        {
            if (now >= _nextInventory)
            {
                _interfaces = NetworkInterface.GetAllNetworkInterfaces().Where(IsEligible).ToArray();
                var identity = string.Join("|", _interfaces.Select(n => n.Id).Order());
                if (identity != _inventory) { Reset(); _inventory = identity; }
                _nextInventory = now.AddSeconds(10);
            }
            long received = 0, sent = 0;
            if (_interfaces.Length == 0) { Reset(); return null; }
            foreach (var adapter in _interfaces)
            {
                var stats = adapter.GetIPv4Statistics();
                received += stats.BytesReceived; sent += stats.BytesSent;
            }
            var tick = Stopwatch.GetTimestamp();
            var baseline = _previous;
            _previous = new(tick, received, sent);
            if (baseline is null) return null;
            var seconds = (tick - baseline.Tick) / (double)Stopwatch.Frequency;
            if (seconds < .1) return null;
            // 每秒读取一次，按真实经过时长计算两次计数器之间的平均速率。
            var down = Math.Max(0, received - baseline.Received) / seconds / 1024;
            var up = Math.Max(0, sent - baseline.Sent) / seconds / 1024;
            return new(now, down, up);
        }
        catch { _nextInventory = DateTimeOffset.MinValue; Reset(); return null; }
    }

    private static bool IsEligible(NetworkInterface adapter)
    {
        if (adapter.OperationalStatus != OperationalStatus.Up || adapter.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)) return false;
        var name = adapter.Name + " " + adapter.Description;
        return !new[] { "virtual", "hyper-v", "vmware", "virtualbox", "clash", "tun", "tap", "vpn", "loopback" }.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
    }
    private sealed record Totals(long Tick, long Received, long Sent);
}
