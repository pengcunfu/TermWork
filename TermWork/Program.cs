using TermWork.Core;
using TermWork.Host.Infrastructure;

namespace TermWork.Host;

public static class Program
{
    [STAThread]
    public static int Main()
    {
        string? openPath = StartupArguments.ParseOpenPath(
            Environment.GetCommandLineArgs().Skip(1).ToList());

        // 资源管理器右键菜单再次启动时，优先交给已运行的实例打开目录。
        if (openPath is not null && OpenRequestPipe.TrySend(openPath))
            return 0;

        var app = new App(openPath);
        app.InitializeComponent();
        return app.Run();
    }
}
