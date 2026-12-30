using SigxorWorkbench.Core;
using SigxorWorkbench.Core.Updates;
using SigxorWorkbench.Host.Infrastructure;
using SigxorWorkbench.Host.WebShell;

namespace SigxorWorkbench.Host;

public static class Program
{
    [STAThread]
    public static int Main()
    {
        List<string> args = Environment.GetCommandLineArgs().Skip(1).ToList();

        // 内嵌更新器助手模式：不抢单实例、不初始化 WPF，先于一切界面逻辑执行。
        if (StartupArguments.IsUpdaterMode(args))
            return Updater.Run(args.Skip(1).ToArray());

        string? openPath = StartupArguments.ParseOpenPath(args);

        // 发布版单实例：已有实例在运行时，把请求交给它（有目录则打开目录，否则激活窗口）后退出。
        // 开发版（Debug 构建或指向 Vite dev server）不限制多开。
        SingleInstanceGuard? singleInstance = null;
        if (!WebShellWindow.IsDevMode)
        {
            if (openPath is not null && OpenRequestPipe.TrySend(openPath))
                return 0;
            if (!SingleInstanceGuard.TryAcquire(out singleInstance))
            {
                if (openPath is null)
                    OpenRequestPipe.TryActivate();
                return 0;
            }
        }
        else if (openPath is not null && OpenRequestPipe.TrySend(openPath))
        {
            // 开发版不限多实例，但「在燧岚工作台打开」仍优先交给已运行的实例。
            return 0;
        }

        try
        {
            var app = new App(openPath, StartupArguments.ParseUpdateNotice(args));
            app.InitializeComponent();
            return app.Run();
        }
        finally
        {
            singleInstance?.Dispose();
        }
    }
}
