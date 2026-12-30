using System.IO;
using System.Windows;
using System.Windows.Threading;
using SigxorWorkbench.Core;
using SigxorWorkbench.Core.Services;
using SigxorWorkbench.Host.Infrastructure;
using SigxorWorkbench.Host.WebShell;

namespace SigxorWorkbench.Host;

public partial class App : Application
{
    private readonly string? _initialOpenPath;
    private readonly StartupNotice? _startupNotice;
    private OpenRequestServer? _openServer;

    public App() : this(null, null)
    {
    }

    public App(string? initialOpenPath, StartupNotice? startupNotice = null)
    {
        _initialOpenPath = initialOpenPath;
        _startupNotice = startupNotice;
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CoreServices.Initialize();
        DispatcherUnhandledException += OnUnhandledException;

        var window = new WebShellWindow
        {
            PendingOpenPath = _initialOpenPath,
            StartupNotice = _startupNotice,
        };
        MainWindow = window;
        window.Show();

        _openServer = new OpenRequestServer(OpenRequestPipe.PipeName, path =>
        {
            if (Dispatcher.HasShutdownStarted)
                return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (MainWindow is not WebShellWindow target)
                    return;
                if (OpenRequestPipe.IsActivateRequest(path))
                    target.RequestActivate();
                else
                    target.RequestOpenWorkspace(path);
            }));
        });
        _openServer.Start();

        _ = window.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _openServer?.Dispose();
        _openServer = null;
        CoreServices.Shutdown();
        base.OnExit(e);
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogError(e.Exception);
        e.Handled = true;
    }

    public static void LogError(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            File.AppendAllText(
                Path.Combine(AppPaths.LogDirectory, "host.log"),
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}\n\n");
        }
        catch
        {
            // 写日志失败不影响运行
        }
    }
}
