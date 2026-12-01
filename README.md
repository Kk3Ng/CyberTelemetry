# CyberTelemetry

🎧 游戏打到一半，耳边这首歌叫什么来着？瞄一眼旁边的小竖屏就知道了。再往上看，网速曲线刚爬了个小山坡，磁盘还剩多少空间、哪个进程正忙，也都看得清。CyberTelemetry 用 C# 和 WPF 把这些消息排进一块 800 × 1280 的 Windows 副屏。

Keep your game on the main screen. A glance to the side tells you what’s playing, which disk is filling up and whether that download has picked up speed. CyberTelemetry is a C# and WPF dashboard for an 800 × 1280 portrait monitor on Windows. It also shows CPU and memory use, active processes and a clock. GPU readings depend on your driver and sensors.

![Dashboard rendered with synthetic sample data](docs/preview.png)

## 为什么单独做一块副屏？

打一场游戏、渲染一段视频，或者给 NAS 传一批照片时，你可能只想知道「还在传吗？」切出去看任务管理器，再切去播放器找歌名，回来的时候已经忘了刚才盯着哪儿。桌边那块窄窄的竖屏反倒一直空着。CyberTelemetry 把这些只值得瞄一眼的信息放到那里。

- **看一分钟的变化。** 网速曲线保留最近的采样，眼睛扫过去就能分清刚才是短暂的峰值，还是下载一直有速度。旁边的 CPU、内存和进程排行，方便你决定要不要打开更详细的诊断工具。
- **给一小块屏幕排好座位。** 时钟、磁盘余量和当前媒体共用竖向布局。播放信息来自 Windows 媒体会话。拔掉配置好的副屏时，面板会隐藏，重新接上后再显示。没有副屏也能用下方的渲染命令预览这套布局。

**Why build it?** A transfer graph is useful during a game or a render, but opening a monitoring window covers the thing you’re trying to watch. This WPF panel puts the recent network trend, busy processes and remaining disk space on a dedicated portrait display. It also reads the current Windows media session, so the song title is already there when you wonder what’s playing. The synthetic preview shows how the same layout handles multiple drives before you plug in a display.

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
