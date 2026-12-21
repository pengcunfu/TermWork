namespace TermWork.Core.Codex.Models;

/// <summary>Codex 会话元数据（来自 ~/.codex/sessions 下的 rollout jsonl 记录）。</summary>
public sealed class CodexSessionInfo
{
    public string SessionId { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>首条用户输入（截断后的摘要）。</summary>
    public string? Prompt { get; set; }
    public string? Branch { get; set; }
    /// <summary>入口程序：codex-tui / codex_exec / Codex Desktop 等。</summary>
    public string? Originator { get; set; }
    /// <summary>会话来源：cli / exec / vscode 等。</summary>
    public string? Source { get; set; }
    /// <summary>最近更新时间（UTC，ISO 8601）。</summary>
    public string UpdatedAt { get; set; } = "";
    public long SizeBytes { get; set; }
}
