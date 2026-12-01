using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using CyberTelemetry.Configuration;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace CyberTelemetry.Services;

// 将副屏生命周期与数据、排版分离；始终以物理像素校准混合 DPI 的窗口。
public sealed class DesktopWindowHost : IDisposable
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80, WsExAppWindow = 0x40000, WsExNoActivate = 0x08000000;
    private const int WmDisplayChange = 0x7E, WmDpiChanged = 0x2E0, WmDeviceChange = 0x219;
    private const int WmPowerBroadcast = 0x218, PbtPowerSettingChange = 0x8013;
    private static readonly Guid DisplayStateGuid = new("6FE69556-704A-47A0-8F24-C28D936FDA47");
    private readonly Window _window;
    private readonly PanelSettings _settings;
    private readonly Action _disksChanged;
    private HwndSource? _source;
    private nint _powerHandle;
    private Forms.Screen? _target;
    private bool _displayPowerOn = true, _sessionAllows = true, _disposed;
    private volatile bool _shown;

    public DesktopWindowHost(Window window, PanelSettings settings, Action disksChanged)
    {
        _window = window;
        _settings = settings;
        _disksChanged = disksChanged;
    }

    public bool IsVisible => _shown;
    public string State { get; private set; } = "初始化";

    public void Attach()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        SetWindowLongPtr(handle, GwlExStyle, new nint((style | WsExToolWindow | WsExNoActivate) & ~WsExAppWindow));
        _source = HwndSource.FromHwnd(handle);
        _source?.AddHook(MessageHook);
        var guid = DisplayStateGuid;
        _powerHandle = RegisterPowerSettingNotification(handle, ref guid, 0);
        SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
        SystemEvents.SessionSwitch += SessionSwitch;
        Refresh();
    }

    public void Refresh(bool forceBounds = false)
    {
        if (_disposed) return;
        if (!_window.Dispatcher.CheckAccess())
        {
            _window.Dispatcher.BeginInvoke(new Action(() => Refresh(forceBounds)));
            return;
        }
        var previous = _target;
        var screens = Forms.Screen.AllScreens;
        _target = screens.FirstOrDefault(s => string.Equals(s.DeviceName, _settings.TargetDisplayDevice, StringComparison.OrdinalIgnoreCase)
            && s.Bounds.Width == _settings.TargetDisplayWidth && s.Bounds.Height == _settings.TargetDisplayHeight)
            ?? screens.FirstOrDefault(s => !s.Primary && s.Bounds.Width == _settings.TargetDisplayWidth && s.Bounds.Height == _settings.TargetDisplayHeight);
        var remote = IsRemote();
        var shouldShow = _target is not null && _displayPowerOn && _sessionAllows && !remote;
        State = remote ? "远程会话隐藏" : !_sessionAllows ? "会话隐藏" : !_displayPowerOn ? "屏幕休眠隐藏" : _target is null ? "副屏未连接" : "副屏显示";
        var handle = new WindowInteropHelper(_window).Handle;
        if (handle == nint.Zero) { _shown = shouldShow; return; }
        var actualVisible = IsWindowVisible(handle);
        if (!shouldShow)
        {
            if (actualVisible) ShowWindow(handle, 0);
            _shown = false;
            foreach (Window owned in _window.OwnedWindows) owned.Hide();
            return;
        }
        if (!actualVisible) ShowWindow(handle, 4);
        _shown = true;
        var bounds = _target!.Bounds;
        var changed = previous is null || previous.DeviceName != _target.DeviceName || previous.Bounds != bounds;
        var matches = GetWindowRect(handle, out var rect) && rect.Left == bounds.Left && rect.Top == bounds.Top
            && rect.Right == bounds.Right && rect.Bottom == bounds.Bottom;
        if (forceBounds || !actualVisible || changed || !matches)
            SetWindowPos(handle, new nint(_settings.AlwaysOnTop ? -1 : -2), bounds.X, bounds.Y, bounds.Width, bounds.Height, 0x20 | 0x10 | 0x40);
    }

    public void CorrectBounds()
    {
        Refresh(true);
        _window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => Refresh(true)));
    }

    private void DisplaySettingsChanged(object? sender, EventArgs e) =>
        _window.Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(CorrectBounds));

    private void SessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        bool? allow = e.Reason switch
        {
            SessionSwitchReason.ConsoleConnect or SessionSwitchReason.SessionLogon or SessionSwitchReason.SessionUnlock => true,
            SessionSwitchReason.RemoteConnect or SessionSwitchReason.ConsoleDisconnect or SessionSwitchReason.SessionLock or SessionSwitchReason.SessionLogoff => false,
            _ => null
        };
        if (allow is null) return;
        _window.Dispatcher.BeginInvoke(new Action(() => { _sessionAllows = allow.Value; CorrectBounds(); }));
    }

    private nint MessageHook(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == WmDeviceChange) _disksChanged();
        if (message is WmDisplayChange or WmDpiChanged)
            _window.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(CorrectBounds));
        if (message == WmPowerBroadcast && wParam.ToInt64() == PbtPowerSettingChange && lParam != nint.Zero)
        {
            var setting = Marshal.PtrToStructure<PowerSetting>(lParam);
            if (setting.Guid == DisplayStateGuid && setting.Length >= 1)
            {
                _displayPowerOn = Marshal.ReadByte(lParam, Marshal.SizeOf<PowerSetting>()) != 0;
                CorrectBounds();
            }
        }
        return nint.Zero;
    }

    private static bool IsRemote()
    {
        if (GetSystemMetrics(0x1000) != 0) return true;
        using var process = Process.GetCurrentProcess();
        nint buffer = 0;
        try
        {
            if (WTSQuerySessionInformation(0, process.SessionId, 16, out buffer, out var bytes) && buffer != 0 && bytes >= 2)
                return Marshal.ReadInt16(buffer) != 0;
        }
        finally { if (buffer != 0) WTSFreeMemory(buffer); }
        return Forms.SystemInformation.TerminalServerSession;
    }

    public object Diagnostics()
    {
        var handle = new WindowInteropHelper(_window).Handle;
        GetWindowRect(handle, out var r);
        var topmost = (GetWindowLongPtr(handle, GwlExStyle).ToInt64() & 0x8) != 0;
        return new { state = State, visible = IsWindowVisible(handle), topmost, x = r.Left, y = r.Top, width = r.Right - r.Left, height = r.Bottom - r.Top };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        SystemEvents.SessionSwitch -= SessionSwitch;
        if (_powerHandle != 0) UnregisterPowerSettingNotification(_powerHandle);
        _source?.RemoveHook(MessageHook);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)] private struct PowerSetting { public Guid Guid; public uint Length; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint h, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint h);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint h, int command);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint h, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint h, int index, nint value);
    [DllImport("user32.dll")] private static extern nint RegisterPowerSettingNotification(nint h, ref Guid guid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnregisterPowerSettingNotification(nint h);
    [DllImport("wtsapi32.dll")] private static extern bool WTSQuerySessionInformation(nint server, int session, int info, out nint buffer, out int bytes);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
}
