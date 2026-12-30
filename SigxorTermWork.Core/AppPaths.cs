namespace SigxorTermWork.Core;

/// <summary>
/// 数据目录约定：用户数据在 文档\FNSoftware\SigxorTermWork，缓存/日志在 AppData 子目录。
/// 测试或便携场景可用环境变量 SIGXORTERMWORK_DATA_DIR 覆盖。
/// 首次启动只读导入改名前的 文档\FNSoftware\TermWork 用户数据（不修改、不删除旧目录）。
/// </summary>
public static class AppPaths
{
    public const string VendorName = "FNSoftware";
    public const string ProductName = "SigxorTermWork";
    public const string DataDirectoryEnvVar = "SIGXORTERMWORK_DATA_DIR";

    /// <summary>标识改名前的旧产品标识（旧数据目录名是历史事实，仅用于只读导入）。</summary>
    public const string LegacyProductName = "TermWork";

    /// <summary>首次导入完成后在数据目录写入的标记文件，保证导入幂等。</summary>
    public const string LegacyImportMarker = ".legacy-imported";

    public static string UserDataDirectory
    {
        get
        {
            string? custom = Environment.GetEnvironmentVariable(DataDirectoryEnvVar);
            if (!string.IsNullOrWhiteSpace(custom))
                return Path.GetFullPath(custom.Trim());
            return DefaultUserDataDirectory;
        }
    }

    public static string DefaultUserDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        VendorName,
        ProductName);

    /// <summary>标识改名前的用户数据目录（原 TermWork）：首次启动只读导入，不改动其中文件。</summary>
    public static string LegacyUserDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        VendorName,
        LegacyProductName);

    /// <summary>是否用 SIGXORTERMWORK_DATA_DIR 覆盖了默认用户数据目录（测试 / 便携 / 多实例隔离）。</summary>
    public static bool HasCustomUserDataDirectory =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DataDirectoryEnvVar));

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

        // 自定义数据目录（测试 / 便携 / 多实例隔离）不导入，避免读写用户真实数据目录。
        if (!HasCustomUserDataDirectory)
            ImportLegacyData(LegacyUserDataDirectory, UserDataDirectory);
    }

    /// <summary>
    /// 把旧数据目录中的用户数据只读复制到新数据目录：目标文件已存在时不覆盖，
    /// 完成后写入标记保证幂等；任何异常都吞掉，不阻塞启动，旧目录保持不动。
    /// </summary>
    public static bool ImportLegacyData(string legacyDirectory, string targetDirectory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(legacyDirectory) || string.IsNullOrWhiteSpace(targetDirectory))
                return false;
            string legacy = Path.GetFullPath(legacyDirectory);
            string target = Path.GetFullPath(targetDirectory);
            if (string.Equals(legacy, target, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!Directory.Exists(legacy))
                return false;

            Directory.CreateDirectory(target);
            string marker = Path.Combine(target, LegacyImportMarker);
            if (File.Exists(marker))
                return false;

            foreach (string name in new[] { "workspaces.json", "session.json", "window.json" })
                CopyFileIfMissing(Path.Combine(legacy, name), Path.Combine(target, name));

            foreach (string name in new[] { "icons", "claude-skills", Path.Combine("AppData", "terminal-history") })
                CopyDirectoryIfMissing(Path.Combine(legacy, name), Path.Combine(target, name));

            File.WriteAllText(marker, $"imported from {legacy}{Environment.NewLine}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void CopyFileIfMissing(string source, string destination)
    {
        try
        {
            if (!File.Exists(source) || File.Exists(destination))
                return;
            string? dir = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.Copy(source, destination, overwrite: false);
        }
        catch
        {
            // 单个文件导入失败不影响其余数据与启动
        }
    }

    private static void CopyDirectoryIfMissing(string sourceDirectory, string destinationDirectory)
    {
        try
        {
            if (!Directory.Exists(sourceDirectory))
                return;
            foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(sourceDirectory, sourceFile);
                CopyFileIfMissing(sourceFile, Path.Combine(destinationDirectory, relative));
            }
        }
        catch
        {
            // 目录导入失败不影响启动
        }
    }
}
