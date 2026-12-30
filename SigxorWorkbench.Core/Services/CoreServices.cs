using SigxorWorkbench.Core.Claude.Services;
using SigxorWorkbench.Core.Files.Services;
using SigxorWorkbench.Core.Git.Services;
using SigxorWorkbench.Core.Makefiles.Services;
using SigxorWorkbench.Core.Npm.Services;
using SigxorWorkbench.Core.Resources.Services;
using SigxorWorkbench.Core.Session;
using SigxorWorkbench.Core.Terminal.Services;
using SigxorWorkbench.Core.Workspaces.Services;

namespace SigxorWorkbench.Core.Services;

/// <summary>进程内服务定位器（与 DevEnv 相同风格，无 DI 容器）。</summary>
public static class CoreServices
{
    public static WorkspaceService Workspaces { get; private set; } = null!;
    public static TerminalManager Terminals { get; private set; } = null!;
    public static WorkspaceFileService Files { get; private set; } = null!;
    public static FileWatcherService Watchers { get; private set; } = null!;
    public static GitService Git { get; private set; } = null!;
    public static SessionStore Session { get; private set; } = null!;
    public static WindowStateStore WindowStates { get; private set; } = null!;
    public static ClaudeSessionService ClaudeSessions { get; private set; } = null!;
    public static ClaudeSkillService ClaudeSkills { get; private set; } = null!;
    public static MakefileService Makefiles { get; private set; } = null!;
    public static NpmService Npm { get; private set; } = null!;
    public static ResourceMonitorService Resources { get; private set; } = null!;

    public static void Initialize()
    {
        AppPaths.EnsureDirectories();
        ClaudeHookSetup.EnsureInstalled();
        Workspaces = new WorkspaceService();
        Terminals = new TerminalManager();
        Files = new WorkspaceFileService();
        Watchers = new FileWatcherService();
        Git = new GitService();
        Session = new SessionStore();
        WindowStates = new WindowStateStore();
        ClaudeSessions = new ClaudeSessionService();
        ClaudeSkills = new ClaudeSkillService();
        Makefiles = new MakefileService();
        Npm = new NpmService();
        Resources = new ResourceMonitorService(Terminals);
    }

    public static void Shutdown()
    {
        try { ClaudeSkills?.Dispose(); } catch { }
        try { Watchers?.Dispose(); } catch { }
        try { Terminals?.Dispose(); } catch { }
    }
}
