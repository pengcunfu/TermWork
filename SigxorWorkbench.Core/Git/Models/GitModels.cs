namespace SigxorWorkbench.Core.Git.Models;

public sealed class GitFileChange
{
    public string Path { get; set; } = "";
    public string? OrigPath { get; set; }
    /// <summary>暂存区状态字符（X），'.' 表示无变化。</summary>
    public string Index { get; set; } = ".";
    /// <summary>工作区状态字符（Y），'.' 表示无变化。</summary>
    public string Worktree { get; set; } = ".";
    public bool Staged { get; set; }
    public bool Unstaged { get; set; }
    public bool Untracked { get; set; }
    public bool Conflicted { get; set; }
}

public sealed class GitStatus
{
    public bool IsRepo { get; set; }
    public string? RepoRoot { get; set; }
    public string? Error { get; set; }
    public string Branch { get; set; } = "";
    public bool Detached { get; set; }
    public string? Oid { get; set; }
    public bool HasHead { get; set; }
    public string? Upstream { get; set; }
    public int Ahead { get; set; }
    public int Behind { get; set; }
    public List<GitFileChange> Files { get; set; } = [];
    /// <summary>被 .gitignore 忽略的未跟踪路径（相对仓库根目录，目录不带末尾斜杠）。</summary>
    public List<string> IgnoredPaths { get; set; } = [];
    /// <summary>进行中的 Git 操作：merge / rebase / cherry-pick / revert / bisect；空字符串表示空闲。</summary>
    public string Operation { get; set; } = "";
    /// <summary>操作附加说明，例如 rebase 的 "2/5" 或变基目标分支。</summary>
    public string OperationDetail { get; set; } = "";
    /// <summary>合并 / 变基 / 拣选 / 回滚进行中时待提交的提交信息。</summary>
    public string? MergeMessage { get; set; }
}

public sealed class GitDiffResult
{
    public string Original { get; set; } = "";
    public string Modified { get; set; } = "";
    public string Language { get; set; } = "plaintext";
    public bool IsBinary { get; set; }
    public bool Truncated { get; set; }
    public List<GitHunk> Hunks { get; set; } = [];
    /// <summary>图片文件差异：原始 / 修改后版本的 data URL（文件缺失或超过大小限制时为空）。</summary>
    public string? OriginalImage { get; set; }
    public string? ModifiedImage { get; set; }
}

public sealed class GitHunkLine
{
    /// <summary>context / add / del。</summary>
    public string Kind { get; set; } = "context";
    public int? OldLine { get; set; }
    public int? NewLine { get; set; }
    public string Text { get; set; } = "";
}

public sealed class GitHunk
{
    public string Header { get; set; } = "";
    public int OldStart { get; set; }
    public int OldLines { get; set; }
    public int NewStart { get; set; }
    public int NewLines { get; set; }
    public List<GitHunkLine> Lines { get; set; } = [];
}

public sealed class GitBranch
{
    public string Name { get; set; } = "";
    public bool Current { get; set; }
    public string Sha { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Date { get; set; }
    public bool Remote { get; set; }
    public string? Upstream { get; set; }
    /// <summary>上游跟踪状态，如 "ahead 1, behind 2"。</summary>
    public string? Track { get; set; }
    public int Ahead { get; set; }
    public int Behind { get; set; }
    /// <summary>上游分支已被删除（track 为 gone）。</summary>
    public bool UpstreamGone { get; set; }
}

public sealed class GitRemote
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
}

public sealed class GitTag
{
    public string Name { get; set; } = "";
    public string Sha { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Date { get; set; }
}

public sealed class GitStash
{
    public string Ref { get; set; } = "";
    public string Message { get; set; } = "";
    public string Date { get; set; } = "";
}

public sealed class GitStashDetail
{
    public GitStash Stash { get; set; } = new();
    public List<GitCommitFile> Files { get; set; } = [];
}

public sealed class GitRepositoryInfo
{
    public string Root { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>相对于工作空间根目录的路径；工作空间位于仓库子目录时可能是 ".." 形式。</summary>
    public string RelativePath { get; set; } = "";
    /// <summary>repository / submodule / worktree。</summary>
    public string Kind { get; set; } = "repository";
}

public sealed class GitCommit
{
    public string Sha { get; set; } = "";
    public string Author { get; set; } = "";
    public string Email { get; set; } = "";
    public string Date { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public List<string> Parents { get; set; } = [];
    /// <summary>装饰引用（分支、远端分支、标签、HEAD）。</summary>
    public List<string> Refs { get; set; } = [];
}

public sealed class GitCommitFile
{
    public string Path { get; set; } = "";
    public string Status { get; set; } = "";
    public string? OrigPath { get; set; }
    /// <summary>新增行数；二进制文件为空。</summary>
    public int? Additions { get; set; }
    /// <summary>删除行数；二进制文件为空。</summary>
    public int? Deletions { get; set; }
}

public sealed class GitCommitDetail
{
    public GitCommit Commit { get; set; } = new();
    public List<GitCommitFile> Files { get; set; } = [];
}

public sealed class GitConflictFile
{
    public string Path { get; set; } = "";
    public string Base { get; set; } = "";
    public string Ours { get; set; } = "";
    public string Theirs { get; set; } = "";
    public string Working { get; set; } = "";
    public bool HasBase { get; set; }
    public bool HasOurs { get; set; }
    public bool HasTheirs { get; set; }
    public bool IsBinary { get; set; }
}

public sealed class GitBlameLine
{
    public string Sha { get; set; } = "";
    public string Author { get; set; } = "";
    public string Date { get; set; } = "";
    public string Summary { get; set; } = "";
}

public sealed class GitOperationResult
{
    public bool Ok { get; set; }
    public string Message { get; set; } = "";
}

public sealed class GitIdentity
{
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
}

public sealed class GitCompareResult
{
    public string Base { get; set; } = "";
    public string Target { get; set; } = "";
    public List<GitCommitFile> Files { get; set; } = [];
}

public sealed class GitCliResult
{
    public int ExitCode { get; set; }
    public string StdOut { get; set; } = "";
    public string StdErr { get; set; } = "";
    public byte[] StdOutBytes { get; set; } = [];
    public bool TimedOut { get; set; }
    public bool Success => ExitCode == 0 && !TimedOut;
}
