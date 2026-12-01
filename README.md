# CyberTelemetry

A Windows secondary-monitor dashboard built with C# and WPF. Its native 800 × 1280 portrait layout combines CPU and memory utilization, disk capacity, network history, active processes, a clock and the current Windows media session. GPU metrics depend on the available driver and sensor readings.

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
