using System.Diagnostics;
using System.Windows;
using System.Windows.Interop;
using CyberTelemetry.Configuration;

namespace CyberTelemetry;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsSingleInstanceMutex;

    public PanelSettings Settings { get; private set; } = new();

    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args is ["--self-test", var testFolder])
        {
            Task.Run(() => Services.DiagnosticChecks.RunAsync(testFolder)).GetAwaiter().GetResult();
            Shutdown();
            return;
        }

        if (e.Args is ["--render-test", var folder])
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
            var preview = new MainWindow(new PanelSettings(), renderTest: true);
            preview.RenderTest(folder);
            Shutdown();
            return;
        }

        _singleInstanceMutex = new Mutex(true, @"Local\CyberTelemetryPanel", out var isFirstInstance);
        _ownsSingleInstanceMutex = isFirstInstance;
        if (!isFirstInstance)
        {
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            Shutdown();
            return;
        }

        Settings = PanelSettings.Load();

        try
        {
            Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
        }

        if (Settings.SoftwareRendering)
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }

        var window = new MainWindow(Settings);
        MainWindow = window;
        window.Show();

        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstanceMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }

        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }
}
