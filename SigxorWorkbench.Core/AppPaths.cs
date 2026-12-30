namespace SigxorWorkbench.Core;

/// <summary>
/// 数据目录约定：用户数据在 文档\FNSoftware\SigxorWorkbench，缓存/日志在 AppData 子目录。
/// 测试或便携场景可用环境变量 SIGXORWORKBENCH_DATA_DIR 覆盖。
/// 首次启动只读导入改名前的 文档\FNSoftware\SigxorTermWork 与更早的 文档\FNSoftware\TermWork
/// 用户数据（不修改、不删除旧目录）。
/// </summary>
public static class AppPaths
{
    public const string VendorName = "FNSoftware";
    public const string ProductName = "SigxorWorkbench";
    public const string DataDirectoryEnvVar = "SIGXORWORKBENCH_DATA_DIR";

    /// <summary>标识改名前的旧产品标识，按新到旧排列（旧数据目录名是历史事实，仅用于只读导入）。</summary>
    public static readonly string[] LegacyProductNames = ["SigxorTermWork", "TermWork"];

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

    /// <summary>标识改名前的用户数据目录（按新到旧：SigxorTermWork、TermWork）：首次启动只读导入，不改动其中文件。</summary>
    public static IReadOnlyList<string> LegacyUserDataDirectories => LegacyProductNames
        .Select(name => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            VendorName,
            name))
        .ToArray();

    /// <summary>上一版标识的用户数据目录（原 SigxorTermWork），保留给只读导入与测试使用。</summary>
    public static string LegacyUserDataDirectory => LegacyUserDataDirectories[0];

    /// <summary>是否用 SIGXORWORKBENCH_DATA_DIR 覆盖了默认用户数据目录（测试 / 便携 / 多实例隔离）。</summary>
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
            ImportLegacyData(LegacyUserDataDirectories, UserDataDirectory);
    }

    /// <summary>
    /// 按顺序把多个旧数据目录中的用户数据只读复制到新数据目录：目标文件已存在时不覆盖，
    /// 优先取较新的旧目录，缺失文件由较旧目录补齐；完成后写入标记保证幂等；
    /// 任何异常都吞掉，不阻塞启动，旧目录保持不动。
    /// </summary>
    public static bool ImportLegacyData(
        IReadOnlyCollection<string> legacyDirectories,
        string targetDirectory)
    {
        try
        {
            if (legacyDirectories.Count == 0 || string.IsNullOrWhiteSpace(targetDirectory))
                return false;
            string target = Path.GetFullPath(targetDirectory);
            string marker = Path.Combine(target, LegacyImportMarker);
            if (File.Exists(marker))
                return false;

            var sources = new List<string>();
            foreach (string candidate in legacyDirectories)
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;
                string legacy = Path.GetFullPath(candidate);
                if (string.Equals(legacy, target, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Directory.Exists(legacy))
                    sources.Add(legacy);
            }
            if (sources.Count == 0)
                return false;

            Directory.CreateDirectory(target);
            foreach (string legacy in sources)
                CopyLegacyUserData(legacy, target);

            File.WriteAllText(
                marker,
                $"imported from {string.Join(", ", sources)}{Environment.NewLine}");
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 把旧数据目录中的用户数据只读复制到新数据目录：目标文件已存在时不覆盖，
    /// 完成后写入标记保证幂等；任何异常都吞掉，不阻塞启动，旧目录保持不动。
    /// </summary>
    public static bool ImportLegacyData(string legacyDirectory, string targetDirectory) =>
        ImportLegacyData([legacyDirectory], targetDirectory);

    private static void CopyLegacyUserData(string legacy, string target)
    {
        foreach (string name in new[] { "workspaces.json", "session.json", "window.json" })
            CopyFileIfMissing(Path.Combine(legacy, name), Path.Combine(target, name));

        foreach (string name in new[] { "icons", "claude-skills", Path.Combine("AppData", "terminal-history") })
            CopyDirectoryIfMissing(Path.Combine(legacy, name), Path.Combine(target, name));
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
