namespace SigxorWorkbench.Core.Claude.Models;

/// <summary>技能目录下的单个文件。</summary>
public sealed class ClaudeSkillFileInfo
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public bool IsMarkdown { get; set; }
}

/// <summary>扫描到的 Claude Code 技能（目录 + SKILL.md）。</summary>
public sealed class ClaudeSkillInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>user（~/.claude/skills）或 project（工作空间 .claude/skills）。</summary>
    public string Source { get; set; } = "user";
    public string DirName { get; set; } = "";
    public string DirectoryPath { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
    public List<ClaudeSkillFileInfo> Files { get; set; } = [];
}

/// <summary>读取到的技能文件内容。</summary>
public sealed class ClaudeSkillContent
{
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "text";
    public string Language { get; set; } = "plaintext";
    public string Encoding { get; set; } = "utf-8";
    public string Eol { get; set; } = "lf";
    public string Content { get; set; } = "";
    public bool IsBinary { get; set; }
    public bool IsMarkdown { get; set; }
    public bool Truncated { get; set; }
    public long Size { get; set; }
    public double MtimeMs { get; set; }
}

/// <summary>技能目录实时备份的状态。</summary>
public sealed class ClaudeSkillSyncStatus
{
    public string SourceDir { get; set; } = "";
    public string BackupDir { get; set; } = "";
    public bool SourceExists { get; set; }
    public bool BackupExists { get; set; }
    public bool Watching { get; set; }
    public bool Syncing { get; set; }
    public string? SyncedAt { get; set; }
    public int FileCount { get; set; }
    public string? LastError { get; set; }
}

/// <summary>一次同步 / 恢复的结果。</summary>
public sealed class ClaudeSkillSyncResult
{
    public bool Ok { get; set; }
    public int Copied { get; set; }
    public int Deleted { get; set; }
    public int FileCount { get; set; }
    public string? SyncedAt { get; set; }
    public string? Error { get; set; }
}
