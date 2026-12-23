using TermWork.Core;
using TermWork.Core.Updates;
using TermWork.Host.Infrastructure;

namespace TermWork.Host;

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

        // 资源管理器右键菜单再次启动时，优先交给已运行的实例打开目录。
        if (openPath is not null && OpenRequestPipe.TrySend(openPath))
            return 0;

        var app = new App(openPath, StartupArguments.ParseUpdateNotice(args));
        app.InitializeComponent();
        return app.Run();
    }
}
