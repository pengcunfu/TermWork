namespace TermWork.Core;

/// <summary>
/// 数据目录约定：用户数据在 文档\FNSoftware\TermWork，缓存/日志在 AppData 子目录。
/// 测试或便携场景可用环境变量 TERMWORK_DATA_DIR 覆盖。
/// </summary>
public static class AppPaths
{
    public static string UserDataDirectory
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable("TERMWORK_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(custom))
                return Path.GetFullPath(custom.Trim());
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "FNSoftware",
                "TermWork");
        }
    }

    /// <summary>是否用 TERMWORK_DATA_DIR 覆盖了默认用户数据目录（测试 / 便携 / 多实例隔离）。</summary>
    public static bool HasCustomUserDataDirectory =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TERMWORK_DATA_DIR"));

    public static string LocalDataDirectory => Path.Combine(UserDataDirectory, "AppData");

    public static string WorkspacesFile => Path.Combine(UserDataDirectory, "workspaces.json");

    public static string IconsDirectory => Path.Combine(UserDataDirectory, "icons");

    public static string SessionFile => Path.Combine(UserDataDirectory, "session.json");

    public static string WindowStateFile => Path.Combine(UserDataDirectory, "window.json");

    public static string LogDirectory => Path.Combine(LocalDataDirectory, "logs");

    public static string TerminalHistoryDirectory => Path.Combine(LocalDataDirectory, "terminal-history");

    public static void EnsureDirectories()
    {
        Directory.CreateDirectory(UserDataDirectory);
        Directory.CreateDirectory(LocalDataDirectory);
        Directory.CreateDirectory(IconsDirectory);
        Directory.CreateDirectory(LogDirectory);
        Directory.CreateDirectory(TerminalHistoryDirectory);
    }
}
