using System.Security.Cryptography;
using System.Text;
using SigxorWorkbench.Core.Terminal.Models;

namespace SigxorWorkbench.Core.Terminal.Services;

/// <summary>
/// 为每个终端准备独立的命令历史文件，并生成对应 shell 的启动参数 / 环境变量：
/// PowerShell 通过 -NoExit -Command 在首次读取历史前改写 PSReadLine 的 HistorySavePath；
/// Git Bash 通过 HISTFILE 环境变量指向独立文件；cmd 本身按进程维护历史，无需额外处理。
/// </summary>
internal static class TerminalHistory
{
    public static string? PrepareFile(ShellDefinition shell, string historyKey, string? rootDirectory = null)
    {
        string fileName = shell.Id switch
        {
            "pwsh" or "powershell" => "powershell_history.txt",
            "gitbash" => "bash_history",
            _ => "",
        };
        if (fileName.Length == 0)
            return null;

        string root = string.IsNullOrWhiteSpace(rootDirectory) ? AppPaths.TerminalHistoryDirectory : rootDirectory;
        string directory = Path.Combine(root, SanitizeKey(historyKey));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, fileName);
    }

    public static string BuildArguments(ShellDefinition shell, string? historyFile)
    {
        if (historyFile is null)
            return shell.Arguments;
        return shell.Id is "pwsh" or "powershell"
            ? BuildPowerShellArguments(shell.Arguments, historyFile)
            : shell.Arguments;
    }

    public static void ApplyEnvironment(IDictionary<string, string?> overrides, ShellDefinition shell, string? historyFile)
    {
        if (historyFile is null)
            return;
        if (shell.Id == "gitbash")
        {
            // MSYS2 的 bash 对正斜杠路径兼容性最好
            overrides["HISTFILE"] = historyFile.Replace('\\', '/');
        }
    }

    private static string BuildPowerShellArguments(string baseArguments, string historyFile)
    {
        // 路径放在单引号字符串里，单引号按 PowerShell 规则转义为两个单引号
        string path = historyFile.Replace("'", "''");
        string script = $"try {{ Set-PSReadLineOption -HistorySavePath '{path}' }} catch {{ }}";
        string prefix = string.IsNullOrWhiteSpace(baseArguments) ? "" : baseArguments.TrimEnd() + " ";
        return $"{prefix}-NoExit -Command \"{script}\"";
    }

    private static string SanitizeKey(string key)
    {
        string trimmed = key.Trim();
        if (trimmed.Length is > 0 and <= 64 && trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            return trimmed;
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(trimmed));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }
}
