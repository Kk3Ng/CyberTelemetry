using System.Runtime.InteropServices;
using Microsoft.Win32;
using CyberTelemetry.Models;

namespace CyberTelemetry.Services;

public sealed class DiskSpaceCollector
{
    private readonly Dictionary<string, DriveState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _pinnedDrive;
    private int _generation;

    public DiskSpaceCollector(string pinnedDrive = "N") => _pinnedDrive = pinnedDrive.Trim().TrimEnd(':', '\\').ToUpperInvariant();

    public void Invalidate() => Interlocked.Increment(ref _generation);

    public IReadOnlyList<DiskSnapshot> Read(DateTimeOffset now)
    {
        var descriptors = EnumerateDrives();
        var result = new List<DiskSnapshot>();
        foreach (var drive in descriptors)
        {
            if (!_states.TryGetValue(drive.Letter, out var state) || state.Path != drive.Path)
            {
                state = new DriveState(drive.Path);
                _states[drive.Letter] = state;
            }
            if (state.Pending is { IsCompleted: true })
            {
                var reading = state.Pending.GetAwaiter().GetResult();
                state.Pending = null;
                state.NextRead = now.AddSeconds(reading is null ? 15 : 20);
                state.Snapshot = reading is null ? Offline(drive, "离线") : reading with { Kind = drive.Kind };
            }
            if (state.Generation != _generation && state.Pending is null)
            {
                state.Snapshot = null;
                state.NextRead = DateTimeOffset.MinValue;
                state.Generation = _generation;
            }
            if (state.Pending is null && now >= state.NextRead)
            {
                state.StartedAt = now;
                state.Generation = _generation;
                state.Pending = Task.Run(() => ReadSpace(drive));
            }
            // 超时只标记当前盘离线，保留尚未结束的查询，避免不断新建阻塞线程。
            if (state.Pending is not null && now - state.StartedAt > TimeSpan.FromSeconds(3))
                state.Snapshot = Offline(drive, "离线");
            result.Add(state.Snapshot ?? Offline(drive, "读取中"));
        }
        foreach (var letter in _states.Keys.Except(descriptors.Select(d => d.Letter), StringComparer.OrdinalIgnoreCase).ToArray())
        {
            if (_states[letter].Pending is null || _states[letter].Pending!.IsCompleted)
                _states.Remove(letter);
        }
        return result.OrderBy(d => d.Drive, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private List<DriveDescriptor> EnumerateDrives()
    {
        var drives = new List<DriveDescriptor>();
        var mask = GetLogicalDrives();
        for (var index = 0; index < 26; index++)
        {
            if ((mask & (1u << index)) == 0) continue;
            var letter = ((char)('A' + index)).ToString();
            var path = letter + ":\\";
            var type = GetDriveType(path);
            if (type is not (2 or 3 or 4)) continue;
            drives.Add(new DriveDescriptor(letter, path, type == 4 ? "NAS" : type == 2 ? "移动盘" : string.Empty));
        }
        if (_pinnedDrive.Length == 1 && drives.All(d => d.Letter != _pinnedDrive))
        {
            try
            {
                using var mapping = Registry.CurrentUser.OpenSubKey(@"Network\" + _pinnedDrive);
                if (mapping?.GetValue("RemotePath") is string path && path.StartsWith(@"\\", StringComparison.Ordinal))
                    drives.Add(new DriveDescriptor(_pinnedDrive, path, "NAS"));
            }
            catch { }
        }
        return drives;
    }

    private static DiskSnapshot Offline(DriveDescriptor drive, string status) =>
        new(drive.Letter, 0, 0) { Kind = drive.Kind, IsOnline = false, Status = status };

    private static DiskSnapshot? ReadSpace(DriveDescriptor drive)
    {
        try
        {
            if (!GetDiskFreeSpaceEx(drive.Path, out _, out var total, out var free) || total == 0 || free > total)
                return null;
            return new DiskSnapshot(drive.Letter, (total - free) / 1073741824d, total / 1073741824d)
            { Kind = drive.Kind };
        }
        catch { return null; }
    }

    private sealed record DriveDescriptor(string Letter, string Path, string Kind);
    private sealed class DriveState(string path)
    {
        public string Path { get; } = path;
        public Task<DiskSnapshot?>? Pending { get; set; }
        public DiskSnapshot? Snapshot { get; set; }
        public DateTimeOffset StartedAt { get; set; }
        public DateTimeOffset NextRead { get; set; }
        public int Generation { get; set; }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string rootPath);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong total, out ulong free);
}
