using SigxorWorkbench.Core.Terminal.Models;

namespace SigxorWorkbench.Core.Terminal.Services;

/// <summary>探测本机可用的 shell：pwsh 优先，其次 Windows PowerShell、cmd、Git Bash。</summary>
public static class ShellCatalog
{
    private static readonly Lazy<List<ShellDefinition>> Cached = new(Detect, LazyThreadSafetyMode.ExecutionAndPublication);

    public static List<ShellDefinition> GetShells() => Cached.Value.Select(Clone).ToList();

    public static ShellDefinition Resolve(string? shellId)
    {
        List<ShellDefinition> shells = Cached.Value;
        ShellDefinition? found = !string.IsNullOrWhiteSpace(shellId)
            ? shells.FirstOrDefault(s => string.Equals(s.Id, shellId, StringComparison.OrdinalIgnoreCase) && s.Available)
            : null;
        found ??= shells.FirstOrDefault(s => s.Available);
        return found ?? throw new InvalidOperationException("未找到可用的 shell（pwsh / powershell / cmd）");
    }

    private static List<ShellDefinition> Detect()
    {
        string systemRoot = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        var list = new List<ShellDefinition>();

        // PowerShell 7
        string? pwsh = FindOnPath("pwsh.exe") ?? FirstExisting(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"));
        if (pwsh is not null)
            list.Add(new ShellDefinition { Id = "pwsh", Name = "PowerShell 7", Executable = pwsh, Arguments = "-NoLogo", Available = true });

        // Windows PowerShell 5.1
        string winPs = Path.Combine(systemRoot, @"System32\WindowsPowerShell\v1.0\powershell.exe");
        if (File.Exists(winPs))
            list.Add(new ShellDefinition { Id = "powershell", Name = "Windows PowerShell", Executable = winPs, Arguments = "-NoLogo", Available = true });

        // cmd
        string cmd = Environment.GetEnvironmentVariable("ComSpec") ?? Path.Combine(systemRoot, @"System32\cmd.exe");
        if (File.Exists(cmd))
            list.Add(new ShellDefinition { Id = "cmd", Name = "命令提示符 (cmd)", Executable = cmd, Arguments = "", Available = true });

        // Git Bash
        string? bash = FindGitBash();
        if (bash is not null)
            list.Add(new ShellDefinition { Id = "gitbash", Name = "Git Bash", Executable = bash, Arguments = "--login -i", Available = true, UnixLike = true });

        return list;
    }

    private static string? FindGitBash()
    {
        string? git = FindOnPath("git.exe");
        if (git is not null)
        {
            string? root = Path.GetDirectoryName(Path.GetDirectoryName(git)); // ...\Git\cmd\git.exe -> ...\Git
            if (root is not null)
            {
                string? found = FirstExisting(
                    Path.Combine(root, "bin", "bash.exe"),
                    Path.Combine(root, "usr", "bin", "bash.exe"),
                    // PATH 中 git.exe 位于 ...\Git\mingw64\bin 时，往上退一级找 Git 根目录
                    Path.Combine(root, "..", "bin", "bash.exe"),
                    Path.Combine(root, "..", "usr", "bin", "bash.exe"));
                if (found is not null)
                    return Path.GetFullPath(found);
            }
        }
        return FirstExisting(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Git", "bin", "bash.exe"));
    }

    private static string? FindOnPath(string fileName)
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path))
            return null;
        foreach (string dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(dir.Trim('"'), fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // PATH 中有非法字符时跳过
            }
        }
        return null;
    }

    private static string? FirstExisting(params string[] candidates)
    {
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static ShellDefinition Clone(ShellDefinition s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Executable = s.Executable,
        Arguments = s.Arguments,
        Available = s.Available,
        UnixLike = s.UnixLike,
    };
}
