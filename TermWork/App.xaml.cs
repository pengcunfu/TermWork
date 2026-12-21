using System.IO;
using System.Windows;
using System.Windows.Threading;
using TermWork.Core;
using TermWork.Core.Services;
using TermWork.Host.WebShell;

namespace TermWork.Host;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        CoreServices.Initialize();
        DispatcherUnhandledException += OnUnhandledException;

        var window = new WebShellWindow();
        MainWindow = window;
        window.Show();
        _ = window.InitializeAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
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
