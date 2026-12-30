namespace SigxorWorkbench.Core.Claude.Models;

/// <summary>Claude Code 会话元数据（来自 ~/.claude/projects 下的 jsonl 记录）。</summary>
public sealed class ClaudeSessionInfo
{
    public string SessionId { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>首条用户输入（截断后的摘要）。</summary>
    public string? Prompt { get; set; }
    public string? Branch { get; set; }
    /// <summary>入口类型：claude-vscode / cli / claude-desktop-3p / sdk-cli 等。</summary>
    public string? Entrypoint { get; set; }
    /// <summary>最近更新时间（UTC，ISO 8601）。</summary>
    public string UpdatedAt { get; set; } = "";
    public long SizeBytes { get; set; }
}
