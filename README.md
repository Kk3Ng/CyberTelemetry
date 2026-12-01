# CyberTelemetry

🎧 游戏打到一半，耳边这首歌叫什么来着？瞄一眼旁边的小竖屏就知道了。再往上看，网速曲线刚爬了个小山坡，磁盘还剩多少空间、哪个进程正忙，也都看得清。CyberTelemetry 用 C# 和 WPF 把这些消息排进一块 800 × 1280 的 Windows 副屏。

Keep your game on the main screen. A glance to the side tells you what’s playing, which disk is filling up and whether that download has picked up speed. CyberTelemetry is a C# and WPF dashboard for an 800 × 1280 portrait monitor on Windows. It also shows CPU and memory use, active processes and a clock. GPU readings depend on your driver and sensors.

![Dashboard rendered with synthetic sample data](docs/preview.png)

## Run

Install the .NET 9 SDK with Windows desktop support. From a Windows PowerShell:

```powershell
dotnet build -c Release
dotnet run -c Release --no-build
```

The panel targets the configured secondary display. See `panelsettings.json` for the initial dimensions and weather city. The bundled city is Beijing. For an installed build, edit the copy beside the executable and restart. The optional local Codex quota integration is enabled with `enableCodexQuota` and uses your installed CLI. Custom quota sources can be entered manually. Main-monitor layout, installed media applications and available sensors affect which readings appear.

## Reproduce the preview

```powershell
dotnet run -c Release --no-build -- --render-test artifacts/preview
```

This renders PNGs and layout diagnostics with synthetic values, so it works without a second screen. For live hardware checks, run `dotnet run -c Release --no-build -- --self-test artifacts/checks` on the target PC. The self-test writes local system readings to the folder you specify. The public build accepts an optional temperature snapshot through `cpuTemperatureBridgePath`. The panel can run with CPU temperature unavailable. The user interface is in Chinese. MIT licensed.
