using SigxorWorkbench.Core.Files.Services;
using SigxorWorkbench.Core.Git.Models;

namespace SigxorWorkbench.Core.Git.Services;

/// <summary>Git 面板后端：状态、差异、暂存/提交、分支与历史。所有方法返回结构化结果，不向宿主抛异常。</summary>
public sealed class GitService
{
    private const int DiffMaxBytes = 512 * 1024;

    // 同一路径的并发 status 调用合并为一次 git 进程，避免轮询 / 文件事件把命令队列堆积起来
    private readonly Dictionary<string, Task<GitStatus>> _statusInFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _statusGate = new();

    /// <summary>检测仓库是否处于 merge / rebase / cherry-pick / revert / bisect 中途，并读取待提交信息。</summary>
    private static void PopulateOperationState(string gitDir, GitStatus status)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gitDir) || !Directory.Exists(gitDir))
                return;

            if (Directory.Exists(Path.Combine(gitDir, "rebase-merge")) ||
                Directory.Exists(Path.Combine(gitDir, "rebase-apply")))
            {
                status.Operation = "rebase";
                string step = ReadTextFile(Path.Combine(gitDir, "rebase-merge", "msgnum"));
                string total = ReadTextFile(Path.Combine(gitDir, "rebase-merge", "end"));
                if (step.Length == 0)
                {
                    step = ReadTextFile(Path.Combine(gitDir, "rebase-apply", "next"));
                    total = ReadTextFile(Path.Combine(gitDir, "rebase-apply", "last"));
                }
                if (step.Length > 0 && total.Length > 0)
                    status.OperationDetail = $"{step}/{total}";
            }
            else if (File.Exists(Path.Combine(gitDir, "MERGE_HEAD")))
            {
                status.Operation = "merge";
            }
            else if (File.Exists(Path.Combine(gitDir, "CHERRY_PICK_HEAD")))
            {
                status.Operation = "cherry-pick";
            }
            else if (File.Exists(Path.Combine(gitDir, "REVERT_HEAD")))
            {
                status.Operation = "revert";
            }
            else if (File.Exists(Path.Combine(gitDir, "BISECT_LOG")))
            {
                status.Operation = "bisect";
            }

            if (status.Operation.Length > 0)
            {
                string message = ReadTextFile(Path.Combine(gitDir, "MERGE_MSG"));
                if (message.Length == 0)
                    message = ReadTextFile(Path.Combine(gitDir, "rebase-merge", "message"));
                status.MergeMessage = message.Length > 0 ? message.TrimEnd('\r', '\n') : null;
            }
        }
        catch
        {
            // 状态探测失败不影响 Git 状态展示
        }
    }

    private static string ReadTextFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return "";
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length == 0)
                return "";
            (string text, _) = EncodingService.Decode(bytes);
            return text.Trim();
        }
        catch
        {
            return "";
        }
    }

    public async Task<GitOperationResult> AbortOperationAsync(string repoRoot, string operation)
    {
        string[]? args = operation switch
        {
            "merge" => ["merge", "--abort"],
            "rebase" => ["rebase", "--abort"],
            "cherry-pick" => ["cherry-pick", "--abort"],
            "revert" => ["revert", "--abort"],
            "bisect" => ["bisect", "reset"],
            _ => null,
        };
        if (args is null)
            return new GitOperationResult { Ok = false, Message = "当前没有可中止的操作" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git 操作中止超时" };
        return ToResult(result);
    }

    /// <summary>继续进行中的操作；合并可传入提交框中编辑后的提交信息，其余操作沿用 Git 保存的提交信息。</summary>
    public async Task<GitOperationResult> ContinueOperationAsync(string repoRoot, string operation, string? message = null)
    {
        GitCliResult result;
        switch (operation)
        {
            case "merge":
                if (!string.IsNullOrWhiteSpace(message))
                    result = await GitCli.RunAsync(repoRoot, ["commit", "-F", "-"], stdin: message, timeoutMs: 60000);
                else
                    result = await GitCli.RunAsync(repoRoot, ["merge", "--continue"], timeoutMs: 60000);
                break;
            case "rebase":
                result = await GitCli.RunAsync(repoRoot, ["rebase", "--continue"], timeoutMs: 60000);
                break;
            case "cherry-pick":
                result = await GitCli.RunAsync(repoRoot, ["cherry-pick", "--continue"], timeoutMs: 60000);
                break;
            case "revert":
                result = await GitCli.RunAsync(repoRoot, ["revert", "--continue"], timeoutMs: 60000);
                break;
            default:
                return new GitOperationResult { Ok = false, Message = "当前没有可继续的操作" };
        }
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git 继续操作超时" };
        return ToResult(result);
    }

    public Task<GitStatus> GetStatusAsync(string workspaceRoot)
    {
        string key;
        try { key = Path.GetFullPath(workspaceRoot); }
        catch { key = workspaceRoot; }
        lock (_statusGate)
        {
            if (_statusInFlight.TryGetValue(key, out Task<GitStatus>? running))
                return running;
            Task<GitStatus> task = GetStatusCoreAsync(workspaceRoot);
            _statusInFlight[key] = task;
            _ = task.ContinueWith(
                _ =>
                {
                    lock (_statusGate)
                    {
                        if (_statusInFlight.TryGetValue(key, out Task<GitStatus>? current) && current == task)
                            _statusInFlight.Remove(key);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }
    }

    private async Task<GitStatus> GetStatusCoreAsync(string workspaceRoot)
    {
        try
        {
            if (!Directory.Exists(workspaceRoot))
                return new GitStatus { IsRepo = false, Error = "目录不存在" };

            // 一次调用同时拿到是否仓库内、仓库根目录与 .git 目录，减少轮询时的 git 进程数
            GitCliResult locate = await GitCli.RunAsync(
                workspaceRoot,
                ["rev-parse", "--is-inside-work-tree", "--show-toplevel", "--absolute-git-dir"],
                timeoutMs: 8000).ConfigureAwait(false);
            string[] locateLines = locate.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!locate.Success || locateLines.Length == 0 || locateLines[0] != "true")
                return new GitStatus { IsRepo = false };

            string repoRoot = workspaceRoot;
            if (locateLines.Length > 1 && !string.IsNullOrWhiteSpace(locateLines[1]))
            {
                try { repoRoot = Path.GetFullPath(locateLines[1]); }
                catch { repoRoot = workspaceRoot; }
            }
            string gitDir = locateLines.Length > 2 ? locateLines[2] : "";

            // --no-optional-locks：只读查询不刷新/写回 .git/index，既避免与暂存等写操作抢锁，
            // 也避免每次轮询都触发文件监听从而形成刷新风暴
            GitCliResult status = await GitCli.RunAsync(
                repoRoot,
                ["--no-optional-locks", "status", "--porcelain=v2", "--branch", "-z", "--untracked-files=all", "--ignored=matching"],
                timeoutMs: 15000).ConfigureAwait(false);
            if (!status.Success)
                return new GitStatus { IsRepo = true, RepoRoot = repoRoot, Error = CleanMessage(status) };

            GitStatus parsed = GitStatusParser.Parse(status.StdOut);
            parsed.RepoRoot = repoRoot;
            PopulateOperationState(gitDir, parsed);
            return parsed;
        }
        catch (Exception ex)
        {
            return new GitStatus { IsRepo = false, Error = ex.Message };
        }
    }

    public async Task<GitDiffResult> GetDiffAsync(string repoRoot, string path, string? origPath, bool staged, bool untracked)
    {
        if (IsImagePath(path))
            return await GetImageDiffAsync(repoRoot, path, origPath, staged, untracked).ConfigureAwait(false);

        var result = new GitDiffResult { Language = FileTypeDetector.DetectLanguage(path) };
        try
        {
            if (untracked)
            {
                (string text, bool binary, bool truncated) = ReadWorkingFile(repoRoot, path);
                result.Modified = text;
                result.IsBinary = binary;
                result.Truncated = truncated;
                return result;
            }

            string oldSpec;
            string newSpec;
            if (staged)
            {
                oldSpec = $"HEAD:{(string.IsNullOrEmpty(origPath) ? path : origPath)}";
                newSpec = $":{path}";
            }
            else
            {
                oldSpec = $":{path}";
                newSpec = "";
            }

            (string oldText, bool oldBinary, bool oldTruncated, bool oldExists) = await ShowAsync(repoRoot, oldSpec);
            if (!staged && !oldExists)
            {
                (oldText, oldBinary, oldTruncated, _) = await ShowAsync(repoRoot, $"HEAD:{path}");
            }

            string newText;
            bool newBinary = false;
            bool newTruncated = false;
            if (staged)
            {
                (newText, newBinary, newTruncated, _) = await ShowAsync(repoRoot, newSpec);
            }
            else
            {
                (newText, newBinary, newTruncated) = ReadWorkingFile(repoRoot, path);
            }

            result.Original = oldText;
            result.Modified = newText;
            result.IsBinary = oldBinary || newBinary;
            result.Truncated = oldTruncated || newTruncated;
            if (!result.IsBinary && !result.Truncated && (!staged || string.IsNullOrEmpty(origPath)))
                result.Hunks = await GetHunksAsync(repoRoot, path, staged).ConfigureAwait(false);
            return result;
        }
        catch (Exception ex)
        {
            result.IsBinary = false;
            result.Modified = "";
            result.Original = "";
            throw new InvalidOperationException(ex.Message);
        }
    }

    /// <summary>比较 HEAD 与工作区文件（不区分暂存区），用于编辑器的“查看更改”。</summary>
    public async Task<GitDiffResult> GetHeadDiffAsync(string repoRoot, string path)
    {
        if (IsImagePath(path))
        {
            var imageResult = new GitDiffResult { Language = "plaintext", IsBinary = true };
            try
            {
                _ = WorkspaceFileService.ResolvePath(repoRoot, path);
                imageResult.OriginalImage = await ShowImageAsync(repoRoot, $"HEAD:{path}", path).ConfigureAwait(false);
                imageResult.ModifiedImage = ReadWorkingImage(repoRoot, path);
            }
            catch
            {
                // 返回空图片结果，由前端显示二进制提示
            }
            return imageResult;
        }

        var result = new GitDiffResult { Language = FileTypeDetector.DetectLanguage(path) };
        if (string.IsNullOrWhiteSpace(path))
            return result;
        try
        {
            _ = WorkspaceFileService.ResolvePath(repoRoot, path);
            (string oldText, bool oldBinary, bool oldTruncated, bool oldExists) = await ShowAsync(repoRoot, $"HEAD:{path}");
            (string newText, bool newBinary, bool newTruncated) = ReadWorkingFile(repoRoot, path);
            result.Original = oldExists ? oldText : "";
            result.Modified = newText;
            result.IsBinary = oldBinary || newBinary;
            result.Truncated = oldTruncated || newTruncated;
            return result;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(ex.Message);
        }
    }

    public async Task<GitOperationResult> StageAsync(string repoRoot, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return Ok();
        var args = new List<string> { "add", "-A", "--" };
        args.AddRange(paths);
        return ToResult(await GitCli.RunAsync(repoRoot, args));
    }

    public async Task<GitOperationResult> UnstageAsync(string repoRoot, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return Ok();
        GitCliResult head = await GitCli.RunAsync(repoRoot, ["rev-parse", "--verify", "-q", "HEAD"], timeoutMs: 8000);
        var args = new List<string>();
        if (head.Success)
        {
            args.AddRange(["reset", "-q", "HEAD", "--"]);
        }
        else
        {
            args.AddRange(["rm", "--cached", "-r", "-q", "--"]);
        }
        args.AddRange(paths);
        return ToResult(await GitCli.RunAsync(repoRoot, args));
    }

    public async Task<GitOperationResult> DiscardAsync(string repoRoot, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return Ok();
        var args = new List<string> { "checkout", "--" };
        args.AddRange(paths);
        return ToResult(await GitCli.RunAsync(repoRoot, args));
    }

    public GitOperationResult DeleteUntracked(string repoRoot, IReadOnlyList<string> paths)
    {
        try
        {
            foreach (string path in paths)
            {
                string full = WorkspaceFileService.ResolvePath(repoRoot, path);
                if (Directory.Exists(full))
                    Directory.Delete(full, recursive: true);
                else if (File.Exists(full))
                {
                    File.SetAttributes(full, FileAttributes.Normal);
                    File.Delete(full);
                }
            }
            return Ok();
        }
        catch (Exception ex)
        {
            return new GitOperationResult { Ok = false, Message = ex.Message };
        }
    }

    /// <summary>按 hunk 序号暂存未暂存差异中的一处更改。</summary>
    public Task<GitOperationResult> StageHunkAsync(string repoRoot, string path, int hunkIndex) =>
        ApplyHunkAsync(repoRoot, path, stagedDiff: false, hunkIndex, cached: true, reverse: false);

    /// <summary>按 hunk 序号取消暂存已暂存差异中的一处更改。</summary>
    public Task<GitOperationResult> UnstageHunkAsync(string repoRoot, string path, int hunkIndex) =>
        ApplyHunkAsync(repoRoot, path, stagedDiff: true, hunkIndex, cached: true, reverse: true);

    /// <summary>按 hunk 序号放弃工作区中的一处更改（反向应用到工作树）。</summary>
    public Task<GitOperationResult> DiscardHunkAsync(string repoRoot, string path, int hunkIndex) =>
        ApplyHunkAsync(repoRoot, path, stagedDiff: false, hunkIndex, cached: false, reverse: true);

    /// <summary>按行选区暂存未暂存差异中的部分更改（old 选区为索引区行号，new 选区为工作区行号）。</summary>
    public Task<GitOperationResult> StageLinesAsync(string repoRoot, string path, int oldStart, int oldEnd, int newStart, int newEnd) =>
        ApplyLinesAsync(repoRoot, path, stagedDiff: false, oldStart, oldEnd, newStart, newEnd, cached: true, reverse: false);

    /// <summary>按行选区取消暂存已暂存差异中的部分更改。</summary>
    public Task<GitOperationResult> UnstageLinesAsync(string repoRoot, string path, int oldStart, int oldEnd, int newStart, int newEnd) =>
        ApplyLinesAsync(repoRoot, path, stagedDiff: true, oldStart, oldEnd, newStart, newEnd, cached: true, reverse: true);

    /// <summary>按行选区放弃工作区中的部分更改。</summary>
    public Task<GitOperationResult> DiscardLinesAsync(string repoRoot, string path, int oldStart, int oldEnd, int newStart, int newEnd) =>
        ApplyLinesAsync(repoRoot, path, stagedDiff: false, oldStart, oldEnd, newStart, newEnd, cached: false, reverse: true);

    private static async Task<GitOperationResult> ApplyLinesAsync(
        string repoRoot, string path, bool stagedDiff,
        int oldStart, int oldEnd, int newStart, int newEnd,
        bool cached, bool reverse)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new GitOperationResult { Ok = false, Message = "文件路径为空" };

        GitCliResult diff = await RunFileDiffAsync(repoRoot, path, stagedDiff).ConfigureAwait(false);
        if (!diff.Success)
            return new GitOperationResult { Ok = false, Message = CleanMessage(diff) };

        ParsedGitDiff parsed = GitDiffParser.Parse(diff.StdOut);
        string? patch = GitDiffParser.BuildSelectionPatch(parsed, oldStart, oldEnd, newStart, newEnd);
        if (patch is null)
            return new GitOperationResult { Ok = false, Message = "未选中任何可操作的更改行，请先在差异视图中选择行" };

        var args = new List<string> { "apply" };
        if (cached)
            args.Add("--cached");
        if (reverse)
            args.Add("--reverse");
        args.Add("--whitespace=nowarn");
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, stdin: patch, timeoutMs: 15000).ConfigureAwait(false);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git apply 超时" };
        return ToResult(result);
    }

    private static async Task<GitOperationResult> ApplyHunkAsync(
        string repoRoot, string path, bool stagedDiff, int hunkIndex, bool cached, bool reverse)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new GitOperationResult { Ok = false, Message = "文件路径为空" };

        GitCliResult diff = await RunFileDiffAsync(repoRoot, path, stagedDiff).ConfigureAwait(false);
        if (!diff.Success)
            return new GitOperationResult { Ok = false, Message = CleanMessage(diff) };

        ParsedGitDiff parsed = GitDiffParser.Parse(diff.StdOut);
        if (hunkIndex < 0 || hunkIndex >= parsed.Hunks.Count)
            return new GitOperationResult { Ok = false, Message = "差异已变化，请刷新后重试" };

        var args = new List<string> { "apply" };
        if (cached)
            args.Add("--cached");
        if (reverse)
            args.Add("--reverse");
        args.Add("--whitespace=nowarn");
        string patch = GitDiffParser.BuildPatch(parsed, hunkIndex);
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, stdin: patch, timeoutMs: 15000).ConfigureAwait(false);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git apply 超时" };
        return ToResult(result);
    }

    private static async Task<List<GitHunk>> GetHunksAsync(string repoRoot, string path, bool staged)
    {
        GitCliResult diff = await RunFileDiffAsync(repoRoot, path, staged).ConfigureAwait(false);
        if (!diff.Success)
            return [];
        ParsedGitDiff parsed = GitDiffParser.Parse(diff.StdOut);
        return parsed.Hunks.Select(h => h.Info).ToList();
    }

    private static Task<GitCliResult> RunFileDiffAsync(string repoRoot, string path, bool staged)
    {
        var args = new List<string> { "diff", "--no-color", "--no-ext-diff", "--no-textconv", "--unified=3" };
        if (staged)
            args.Add("--cached");
        args.Add("--");
        args.Add(path);
        return GitCli.RunAsync(repoRoot, args, timeoutMs: 15000);
    }

    public async Task<GitOperationResult> CommitAsync(
        string repoRoot,
        string message,
        bool amend = false,
        bool stageAll = false,
        bool signoff = false,
        bool allowEmpty = false,
        bool noVerify = false,
        bool sign = false)
    {
        if (string.IsNullOrWhiteSpace(message))
            return new GitOperationResult { Ok = false, Message = "提交信息不能为空" };

        if (stageAll)
        {
            // 先暂存仓库内全部更改（含未跟踪文件），再执行提交，等价于 VS Code 的 Commit All
            GitCliResult add = await GitCli.RunAsync(repoRoot, ["add", "-A"], timeoutMs: 30000);
            if (!add.Success)
                return ToResult(add);
        }

        var args = new List<string> { "commit" };
        if (amend)
            args.Add("--amend");
        if (signoff)
            args.Add("--signoff");
        if (sign)
            args.Add("-S");
        if (allowEmpty)
            args.Add("--allow-empty");
        if (noVerify)
            args.Add("--no-verify");
        args.Add("-F");
        args.Add("-");
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, stdin: message, timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git commit 超时" };
        string text = CleanMessage(result);
        return new GitOperationResult { Ok = result.Success, Message = text };
    }

    /// <summary>读取 git config commit.template 指向的提交模板内容。</summary>
    public async Task<string> GetCommitTemplateAsync(string repoRoot)
    {
        GitCliResult config = await GitCli.RunAsync(repoRoot, ["config", "--get", "commit.template"], timeoutMs: 8000);
        if (!config.Success || string.IsNullOrWhiteSpace(config.StdOut))
            return "";
        string templatePath = config.StdOut.Trim();
        try
        {
            if (templatePath.StartsWith("~/") || templatePath.StartsWith("~\\"))
            {
                templatePath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), templatePath[2..]);
            }
            if (!Path.IsPathRooted(templatePath))
                templatePath = Path.Combine(repoRoot, templatePath);
            if (!File.Exists(templatePath))
                return "";
            var info = new FileInfo(templatePath);
            if (info.Length <= 0 || info.Length > 20000)
                return "";
            byte[] bytes = await File.ReadAllBytesAsync(templatePath);
            (string text, _) = EncodingService.Decode(bytes);
            return text.TrimEnd('\r', '\n');
        }
        catch
        {
            return "";
        }
    }

    /// <summary>撤销最后一次提交，保留暂存区与工作区改动（git reset --soft HEAD~1）；根提交则删除分支引用。</summary>
    public async Task<GitOperationResult> UndoLastCommitAsync(string repoRoot)
    {
        GitCliResult head = await GitCli.RunAsync(repoRoot, ["rev-parse", "--verify", "-q", "HEAD"], timeoutMs: 8000);
        if (!head.Success)
            return new GitOperationResult { Ok = false, Message = "当前分支还没有可撤销的提交" };
        GitCliResult parent = await GitCli.RunAsync(repoRoot, ["rev-parse", "--verify", "-q", "HEAD~1"], timeoutMs: 8000);
        if (parent.Success)
            return ToResult(await GitCli.RunAsync(repoRoot, ["reset", "--soft", "HEAD~1"], timeoutMs: 30000));
        // 只有根提交时删除当前分支引用，保留索引中的文件为已暂存状态
        return ToResult(await GitCli.RunAsync(repoRoot, ["update-ref", "-d", "HEAD"], timeoutMs: 15000));
    }

    /// <summary>读取 HEAD 提交的完整提交信息，用于 Amend 时预填。</summary>
    public async Task<string> GetHeadMessageAsync(string repoRoot)
    {
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["log", "-1", "--format=%B"], timeoutMs: 8000);
        if (!result.Success)
            return "";
        return result.StdOut.TrimEnd('\r', '\n');
    }

    public async Task<GitOperationResult> FetchAsync(string repoRoot, bool prune = true, bool all = false)
    {
        var args = new List<string> { "fetch" };
        if (all)
            args.Add("--all");
        if (prune)
            args.Add("--prune");
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 60000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git fetch 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> PullAsync(string repoRoot, bool rebase = false)
    {
        string[] args = rebase ? ["pull", "--rebase"] : ["pull", "--no-edit"];
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git pull 超时" };
        return ToResult(result);
    }

    /// <summary>同步：先拉取再推送；任一步失败即返回对应错误。</summary>
    public async Task<GitOperationResult> SyncAsync(string repoRoot, bool rebase = false)
    {
        GitOperationResult pull = await PullAsync(repoRoot, rebase);
        if (!pull.Ok)
            return new GitOperationResult { Ok = false, Message = "拉取失败：" + pull.Message };
        GitOperationResult push = await PushAsync(repoRoot);
        if (!push.Ok)
            return new GitOperationResult { Ok = false, Message = "推送失败：" + push.Message };
        return new GitOperationResult { Ok = true, Message = "" };
    }

    public async Task<GitOperationResult> PushAsync(string repoRoot, bool forceWithLease = false, bool followTags = false)
    {
        // 无上游分支时用 -u origin HEAD 一并建立关联；有上游则普通推送
        GitCliResult upstream = await GitCli.RunAsync(
            repoRoot, ["rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}"], timeoutMs: 8000);
        if (forceWithLease && !upstream.Success)
            return new GitOperationResult { Ok = false, Message = "当前分支尚未设置上游分支，无法强制推送" };
        var args = new List<string> { "push" };
        if (!upstream.Success)
        {
            args.Add("-u");
            args.Add("origin");
            args.Add("HEAD");
        }
        else
        {
            if (forceWithLease)
                args.Add("--force-with-lease");
            if (followTags)
                args.Add("--follow-tags");
        }
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git push 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> PushTagsAsync(string repoRoot)
    {
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["push", "--tags"], timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git push --tags 超时" };
        return ToResult(result);
    }

    /// <summary>返回当前分支尚未推送到上游的提交 SHA；无上游分支时全部本地提交都视为未推送。</summary>
    public async Task<List<string>> GetUnpushedShasAsync(string repoRoot)
    {
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["log", "--format=%H", "@{u}..HEAD"], timeoutMs: 15000);
        if (!result.Success)
            result = await GitCli.RunAsync(repoRoot, ["log", "--format=%H"], timeoutMs: 15000);
        if (!result.Success)
            return [];
        return result.StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
    }

    public async Task<List<GitBranch>> GetBranchesAsync(string repoRoot)
    {
        GitCliResult local = await GitCli.RunAsync(
            repoRoot,
            [
                "for-each-ref",
                "--format=%(refname:short)%00%(HEAD)%00%(objectname:short)%00%(subject)%00%(committerdate:iso-strict)%00%(upstream:short)%00%(upstream:track,nobracket)",
                "refs/heads",
            ]);
        GitCliResult remote = await GitCli.RunAsync(
            repoRoot,
            [
                "for-each-ref",
                "--format=%(refname:short)%00%(objectname:short)%00%(subject)%00%(committerdate:iso-strict)",
                "refs/remotes",
            ]);
        var result = new List<GitBranch>();
        if (local.Success)
            result.AddRange(GitLogParser.ParseBranches(local.StdOut));
        if (remote.Success)
            result.AddRange(GitLogParser.ParseRemoteBranches(remote.StdOut));
        return result;
    }

    public async Task<List<GitTag>> GetTagsAsync(string repoRoot)
    {
        GitCliResult result = await GitCli.RunAsync(
            repoRoot,
            ["for-each-ref", "--format=%(refname:short)%00%(objectname:short)%00%(subject)%00%(creatordate:iso-strict)", "refs/tags"]);
        return result.Success ? GitLogParser.ParseTags(result.StdOut) : [];
    }

    public async Task<GitOperationResult> CreateTagAsync(string repoRoot, string name, string? target = null, string? message = null)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "标签名不合法" };
        var args = new List<string> { "tag" };
        string cleanMessage = (message ?? "").Trim();
        if (cleanMessage.Length > 0)
        {
            if (cleanMessage.Length > 5000)
                return new GitOperationResult { Ok = false, Message = "标签说明过长" };
            args.Add("-a");
            args.Add(name);
            args.Add("-m");
            args.Add(cleanMessage);
        }
        else
        {
            args.Add(name);
        }
        if (!string.IsNullOrWhiteSpace(target))
        {
            string cleanTarget = target.Trim();
            if (!IsSafeRefName(cleanTarget))
                return new GitOperationResult { Ok = false, Message = "目标提交不合法" };
            args.Add(cleanTarget);
        }
        return ToResult(await GitCli.RunAsync(repoRoot, args));
    }

    public async Task<GitOperationResult> DeleteTagAsync(string repoRoot, string name)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "标签名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["tag", "-d", name]));
    }

    public async Task<List<GitStash>> GetStashesAsync(string repoRoot)
    {
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["stash", "list", "--format=%gd%x1f%gs%x1f%cI"], timeoutMs: 10000);
        return result.Success ? GitLogParser.ParseStashes(result.StdOut) : [];
    }

    public async Task<GitOperationResult> SaveStashAsync(string repoRoot, string? message, bool includeUntracked, bool stagedOnly = false)
    {
        var args = new List<string> { "stash", "push" };
        if (stagedOnly)
            args.Add("--staged");
        else if (includeUntracked)
            args.Add("--include-untracked");
        if (!string.IsNullOrWhiteSpace(message))
        {
            args.Add("-m");
            args.Add(message.Trim());
        }
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git stash 超时" };
        if (result.Success && result.StdOut.Contains("No local changes to save", StringComparison.Ordinal))
            return new GitOperationResult { Ok = false, Message = "没有可储藏的本地更改" };
        return ToResult(result);
    }

    /// <summary>读取单个储藏包含的文件列表与增删统计，用于储藏详情视图。</summary>
    public async Task<GitStashDetail> GetStashDetailAsync(string repoRoot, string stashRef)
    {
        var detail = new GitStashDetail();
        if (ValidateStashRef(stashRef) is null)
            return detail;
        List<GitStash> stashes = await GetStashesAsync(repoRoot).ConfigureAwait(false);
        GitStash? match = stashes.FirstOrDefault(item => item.Ref == stashRef);
        if (match is not null)
            detail.Stash = match;
        else
            detail.Stash = new GitStash { Ref = stashRef, Message = stashRef };

        GitCliResult files = await RunStashShowAsync(repoRoot, stashRef, "--name-status").ConfigureAwait(false);
        if (files.Success)
            detail.Files = GitLogParser.ParseNameStatus(files.StdOut);

        GitCliResult numstat = await RunStashShowAsync(repoRoot, stashRef, "--numstat").ConfigureAwait(false);
        if (numstat.Success)
        {
            Dictionary<string, (int? Additions, int? Deletions)> stats = GitLogParser.ParseNumStat(numstat.StdOut);
            foreach (GitCommitFile file in detail.Files)
            {
                if (stats.TryGetValue(file.Path, out var value))
                {
                    file.Additions = value.Additions;
                    file.Deletions = value.Deletions;
                }
            }
        }
        return detail;
    }

    private static async Task<GitCliResult> RunStashShowAsync(string repoRoot, string stashRef, string mode)
    {
        // 较新的 Git 才能用 --include-untracked 展示储藏中包含的未跟踪文件，不支持时回退
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["stash", "show", "--include-untracked", mode, "-z", stashRef], timeoutMs: 15000);
        if (!result.Success)
        {
            result = await GitCli.RunAsync(
                repoRoot, ["stash", "show", mode, "-z", stashRef], timeoutMs: 15000);
        }
        return result;
    }

    public async Task<GitDiffResult> GetStashFileDiffAsync(
        string repoRoot, string stashRef, string path, string? origPath, string status)
    {
        var result = new GitDiffResult { Language = FileTypeDetector.DetectLanguage(path) };
        if (ValidateStashRef(stashRef) is null || string.IsNullOrWhiteSpace(path))
            return result;
        try
        {
            _ = WorkspaceFileService.ResolvePath(repoRoot, path);
        }
        catch
        {
            return result;
        }
        string oldPath = string.IsNullOrEmpty(origPath) ? path : origPath;
        if (IsImagePath(path))
        {
            result.Language = "plaintext";
            result.IsBinary = true;
            result.OriginalImage = await ShowImageAsync(repoRoot, $"{stashRef}^:{oldPath}", path).ConfigureAwait(false);
            result.ModifiedImage = await ShowImageAsync(repoRoot, $"{stashRef}:{path}", path).ConfigureAwait(false);
            if (result.ModifiedImage is null)
                result.ModifiedImage = await ShowImageAsync(repoRoot, $"{stashRef}^3:{path}", path).ConfigureAwait(false);
            return result;
        }
        (string oldText, bool oldBinary, bool oldTruncated, _) = await ShowAsync(repoRoot, $"{stashRef}^:{oldPath}");
        (string newText, bool newBinary, bool newTruncated, bool newExists) = await ShowAsync(repoRoot, $"{stashRef}:{path}");
        if (!newExists)
        {
            // 兼容未跟踪文件位于第三个父提交的旧版 Git 储藏布局
            (newText, newBinary, newTruncated, _) = await ShowAsync(repoRoot, $"{stashRef}^3:{path}");
        }
        result.Original = oldText;
        result.Modified = newText;
        result.IsBinary = oldBinary || newBinary;
        result.Truncated = oldTruncated || newTruncated;
        return result;
    }

    public Task<GitOperationResult> ApplyStashAsync(string repoRoot, string stashRef) =>
        RunStashCommandAsync(repoRoot, ["stash", "apply", ValidateStashRef(stashRef) ?? ""], stashRef);

    public Task<GitOperationResult> PopStashAsync(string repoRoot, string stashRef) =>
        RunStashCommandAsync(repoRoot, ["stash", "pop", ValidateStashRef(stashRef) ?? ""], stashRef);

    public Task<GitOperationResult> DropStashAsync(string repoRoot, string stashRef) =>
        RunStashCommandAsync(repoRoot, ["stash", "drop", ValidateStashRef(stashRef) ?? ""], stashRef);

    private static async Task<GitOperationResult> RunStashCommandAsync(string repoRoot, string[] args, string stashRef)
    {
        if (ValidateStashRef(stashRef) is null)
            return new GitOperationResult { Ok = false, Message = "储藏引用不合法" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git stash 超时" };
        return ToResult(result);
    }

    private static string? ValidateStashRef(string stashRef)
    {
        if (string.IsNullOrWhiteSpace(stashRef))
            return null;
        string trimmed = stashRef.Trim();
        if (trimmed != stashRef || trimmed.StartsWith('-'))
            return null;
        if (!trimmed.StartsWith("stash@{", StringComparison.Ordinal) || !trimmed.EndsWith('}'))
            return null;
        string inner = trimmed[7..^1];
        return inner.All(char.IsDigit) && inner.Length > 0 ? trimmed : null;
    }

    /// <summary>读取带父提交与装饰引用的提交列表，用于历史图谱。</summary>
    public async Task<List<GitCommit>> GetGraphAsync(
        string repoRoot,
        int limit = 200,
        int skip = 0,
        IReadOnlyList<string>? refs = null,
        string? search = null)
    {
        limit = Math.Clamp(limit, 1, 500);
        skip = Math.Max(0, skip);
        var args = new List<string> { "log" };
        if (refs is { Count: > 0 })
        {
            foreach (string raw in refs)
            {
                string refName = (raw ?? "").Trim();
                if (!IsSafeRefName(refName))
                    continue;
                args.Add(refName);
            }
            if (args.Count == 1)
                args.AddRange(["--branches", "--remotes", "--tags", "HEAD"]);
        }
        else
        {
            args.AddRange(["--branches", "--remotes", "--tags", "HEAD"]);
        }
        args.Add("--date-order");
        if (!string.IsNullOrWhiteSpace(search))
        {
            args.Add("--fixed-strings");
            args.Add("-i");
            args.Add($"--grep={search.Trim()}");
        }
        if (skip > 0)
        {
            args.Add("--skip");
            args.Add(skip.ToString());
        }
        args.Add("-n");
        args.Add(limit.ToString());
        // 使用 for-each-ref 单独填充引用，避免 %D 以逗号分隔时把含逗号的分支名拆坏
        args.Add("--format=%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%s%x1e");
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 20000);
        if (!result.Success)
            return [];
        List<GitCommit> commits = GitLogParser.ParseGraph(result.StdOut);
        await PopulateGraphRefsAsync(repoRoot, commits).ConfigureAwait(false);
        return commits;
    }

    private static async Task PopulateGraphRefsAsync(string repoRoot, List<GitCommit> commits)
    {
        if (commits.Count == 0)
            return;
        var map = new Dictionary<string, GitCommit>(StringComparer.Ordinal);
        foreach (GitCommit commit in commits)
            map[commit.Sha] = commit;

        GitCliResult refs = await GitCli.RunAsync(
            repoRoot,
            [
                "for-each-ref",
                "--format=%(objectname)%00%(*objectname)%00%(refname)%00%(refname:short)%00%(HEAD)",
                "refs/heads",
                "refs/remotes",
                "refs/tags",
            ],
            timeoutMs: 10000);
        bool headMarked = false;
        if (refs.Success)
        {
            foreach (string raw in refs.StdOut.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0)
                    continue;
                string[] parts = line.Split('\0');
                if (parts.Length < 5)
                    continue;
                string fullRef = parts[2];
                string shortName = parts[3];
                if (shortName.Length == 0 || shortName == "HEAD" || shortName.EndsWith("/HEAD", StringComparison.Ordinal))
                    continue;
                string oid = parts[1].Length > 0 ? parts[1] : parts[0];
                if (!map.TryGetValue(oid, out GitCommit? commit))
                    continue;
                if (fullRef.StartsWith("refs/tags/", StringComparison.Ordinal))
                {
                    commit.Refs.Add("tag: " + shortName);
                }
                else if (fullRef.StartsWith("refs/remotes/", StringComparison.Ordinal))
                {
                    commit.Refs.Add(shortName);
                }
                else if (fullRef.StartsWith("refs/heads/", StringComparison.Ordinal))
                {
                    if (parts[4] == "*")
                    {
                        commit.Refs.Add("HEAD -> " + shortName);
                        headMarked = true;
                    }
                    else
                    {
                        commit.Refs.Add(shortName);
                    }
                }
            }
        }
        if (!headMarked)
        {
            GitCliResult head = await GitCli.RunAsync(repoRoot, ["rev-parse", "--verify", "-q", "HEAD"], timeoutMs: 8000);
            if (head.Success && map.TryGetValue(head.StdOut.Trim(), out GitCommit? headCommit))
                headCommit.Refs.Add("HEAD");
        }
    }

    public async Task<GitOperationResult> DeleteBranchAsync(string repoRoot, string name, bool force)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["branch", force ? "-D" : "-d", name]));
    }

    public async Task<GitOperationResult> RenameBranchAsync(string repoRoot, string oldName, string newName)
    {
        if (!IsSafeRefName(oldName) || !IsSafeRefName(newName))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["branch", "-m", oldName, newName]));
    }

    public async Task<GitOperationResult> MergeBranchAsync(string repoRoot, string name)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["merge", "--no-edit", name], timeoutMs: 60000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git merge 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> RebaseAsync(string repoRoot, string name)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["rebase", name], timeoutMs: 60000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git rebase 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> CheckoutRemoteAsync(string repoRoot, string remoteName, string localName)
    {
        if (!IsSafeRefName(remoteName))
            return new GitOperationResult { Ok = false, Message = "远端分支名不合法" };
        string target = string.IsNullOrWhiteSpace(localName) ? remoteName[(remoteName.IndexOf('/') + 1)..] : localName;
        if (!IsSafeRefName(target))
            return new GitOperationResult { Ok = false, Message = "本地分支名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["switch", "-c", target, "--track", remoteName]));
    }

    public async Task<GitOperationResult> RevertCommitAsync(string repoRoot, string sha)
    {
        if (!IsSafeSha(sha))
            return new GitOperationResult { Ok = false, Message = "提交标识不合法" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["revert", "--no-edit", sha], timeoutMs: 60000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git revert 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> CherryPickAsync(string repoRoot, string sha)
    {
        if (!IsSafeSha(sha))
            return new GitOperationResult { Ok = false, Message = "提交标识不合法" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["cherry-pick", sha], timeoutMs: 60000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git cherry-pick 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> ResetAsync(string repoRoot, string sha, string mode)
    {
        if (!IsSafeSha(sha))
            return new GitOperationResult { Ok = false, Message = "提交标识不合法" };
        string flag = mode switch
        {
            "soft" => "--soft",
            "mixed" => "--mixed",
            "hard" => "--hard",
            _ => "",
        };
        if (flag.Length == 0)
            return new GitOperationResult { Ok = false, Message = "重置模式不合法" };
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["reset", flag, sha], timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git reset 超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> CheckoutAsync(string repoRoot, string name)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["switch", name]));
    }

    /// <summary>切出到指定提交或标签（分离头指针状态）。</summary>
    public async Task<GitOperationResult> CheckoutRefAsync(string repoRoot, string name)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "引用名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["switch", "--detach", name]));
    }

    public async Task<GitOperationResult> CreateBranchAsync(string repoRoot, string name)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["switch", "-c", name]));
    }

    /// <summary>从指定提交 / 分支 / 标签创建并切换到新分支。</summary>
    public async Task<GitOperationResult> CreateBranchFromAsync(string repoRoot, string name, string startPoint)
    {
        if (!IsSafeRefName(name))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        string start = startPoint.Trim();
        if (!IsSafeRefName(start))
            return new GitOperationResult { Ok = false, Message = "起始提交不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["switch", "-c", name, start]));
    }

    public async Task<List<GitCommit>> GetLogAsync(string repoRoot, int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 500);
        GitCliResult result = await GitCli.RunAsync(
            repoRoot,
            ["log", "-n", limit.ToString(), "--format=%H%x1f%an%x1f%ae%x1f%aI%x1f%s%x1e"]);
        if (!result.Success)
            return [];
        return GitLogParser.Parse(result.StdOut);
    }

    public async Task<GitCommitDetail> GetCommitDetailAsync(string repoRoot, string sha)
    {
        var detail = new GitCommitDetail();
        if (!IsSafeSha(sha))
            return detail;
        GitCliResult info = await GitCli.RunAsync(
            repoRoot, ["show", "-s", "--format=%H%x1f%P%x1f%an%x1f%ae%x1f%aI%x1f%s%x1f%b", sha]);
        if (info.Success)
        {
            string[] fields = info.StdOut.TrimEnd('\r', '\n').Split('\x1f');
            if (fields.Length >= 6)
            {
                detail.Commit = new GitCommit
                {
                    Sha = fields[0],
                    Parents = fields[1].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList(),
                    Author = fields[2],
                    Email = fields[3],
                    Date = fields[4],
                    Subject = fields[5],
                    Body = fields.Length > 6 ? string.Join('\x1f', fields[6..]).TrimEnd('\r', '\n') : "",
                };
            }
        }
        GitCliResult files = await GitCli.RunAsync(
            repoRoot, ["show", "--pretty=format:", "--name-status", "-z", sha]);
        if (files.Success)
            detail.Files = GitLogParser.ParseNameStatus(files.StdOut);

        GitCliResult numstat = await GitCli.RunAsync(
            repoRoot, ["show", "--pretty=format:", "--numstat", "-z", sha]);
        if (numstat.Success)
        {
            Dictionary<string, (int? Additions, int? Deletions)> stats = GitLogParser.ParseNumStat(numstat.StdOut);
            foreach (GitCommitFile file in detail.Files)
            {
                if (stats.TryGetValue(file.Path, out var value))
                {
                    file.Additions = value.Additions;
                    file.Deletions = value.Deletions;
                }
            }
        }
        return detail;
    }

    public async Task<GitDiffResult> GetCommitFileDiffAsync(
        string repoRoot, string sha, string path, string? origPath, string status)
    {
        var result = new GitDiffResult { Language = FileTypeDetector.DetectLanguage(path) };
        if (!IsSafeSha(sha))
            return result;
        string oldPath = string.IsNullOrEmpty(origPath) ? path : origPath;
        if (IsImagePath(path))
        {
            result.Language = "plaintext";
            result.IsBinary = true;
            result.OriginalImage = await ShowImageAsync(repoRoot, $"{sha}^:{oldPath}", path).ConfigureAwait(false);
            result.ModifiedImage = await ShowImageAsync(repoRoot, $"{sha}:{path}", path).ConfigureAwait(false);
            return result;
        }
        (string oldText, bool oldBinary, bool oldTruncated, _) = await ShowAsync(repoRoot, $"{sha}^:{oldPath}");
        (string newText, bool newBinary, bool newTruncated, _) = await ShowAsync(repoRoot, $"{sha}:{path}");
        result.Original = oldText;
        result.Modified = newText;
        result.IsBinary = oldBinary || newBinary;
        result.Truncated = oldTruncated || newTruncated;
        return result;
    }

    private const int ImageMaxBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".avif",
    };

    public static bool IsImagePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        return ImageExtensions.Contains(Path.GetExtension(path));
    }

    private static string ImageMime(string path)
    {
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            ".avif" => "image/avif",
            _ => "application/octet-stream",
        };
    }

    private static string? BuildImageDataUrl(string path, byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > ImageMaxBytes)
            return null;
        return $"data:{ImageMime(path)};base64,{Convert.ToBase64String(bytes)}";
    }

    private static async Task<string?> ShowImageAsync(string repoRoot, string spec, string path)
    {
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["show", spec], timeoutMs: 20000).ConfigureAwait(false);
        if (!result.Success)
            return null;
        return BuildImageDataUrl(path, result.StdOutBytes);
    }

    private static string? ReadWorkingImage(string repoRoot, string relPath)
    {
        try
        {
            string full = WorkspaceFileService.ResolvePath(repoRoot, relPath);
            if (!File.Exists(full))
                return null;
            var info = new FileInfo(full);
            if (info.Length <= 0 || info.Length > ImageMaxBytes)
                return null;
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] data = new byte[fs.Length];
            int read = fs.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            if (read < data.Length)
                Array.Resize(ref data, read);
            return BuildImageDataUrl(relPath, data);
        }
        catch
        {
            return null;
        }
    }

    private async Task<GitDiffResult> GetImageDiffAsync(
        string repoRoot, string path, string? origPath, bool staged, bool untracked)
    {
        var result = new GitDiffResult { Language = "plaintext", IsBinary = true };
        try
        {
            if (untracked)
            {
                result.ModifiedImage = ReadWorkingImage(repoRoot, path);
                return result;
            }
            string oldSpec;
            if (staged)
            {
                oldSpec = $"HEAD:{(string.IsNullOrEmpty(origPath) ? path : origPath)}";
                result.OriginalImage = await ShowImageAsync(repoRoot, oldSpec, path).ConfigureAwait(false);
                result.ModifiedImage = await ShowImageAsync(repoRoot, $":{path}", path).ConfigureAwait(false);
                return result;
            }
            oldSpec = $":{path}";
            result.OriginalImage = await ShowImageAsync(repoRoot, oldSpec, path).ConfigureAwait(false);
            if (result.OriginalImage is null)
                result.OriginalImage = await ShowImageAsync(repoRoot, $"HEAD:{path}", path).ConfigureAwait(false);
            result.ModifiedImage = ReadWorkingImage(repoRoot, path);
            return result;
        }
        catch
        {
            return result;
        }
    }

    private static async Task<(string Text, bool Binary, bool Truncated, bool Exists)> ShowAsync(string repoRoot, string spec)
    {
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["show", spec]);
        if (!result.Success)
            return ("", false, false, false);
        byte[] bytes = result.StdOutBytes;
        bool truncated = bytes.Length > DiffMaxBytes;
        if (truncated)
            Array.Resize(ref bytes, DiffMaxBytes);
        if (Array.IndexOf(bytes, (byte)0) >= 0)
            return ("", true, truncated, true);
        (string text, _) = EncodingService.Decode(bytes);
        if (truncated)
            text = text.TrimEnd('�');
        return (text, false, truncated, true);
    }

    private static (string Text, bool Binary, bool Truncated) ReadWorkingFile(string repoRoot, string relPath)
    {
        string full = WorkspaceFileService.ResolvePath(repoRoot, relPath);
        if (!File.Exists(full))
            return ("", false, false);
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        int len = (int)Math.Min(fs.Length, DiffMaxBytes);
        byte[] data = new byte[len];
        int read = fs.ReadAtLeast(data, len, throwOnEndOfStream: false);
        if (read < len)
            Array.Resize(ref data, read);
        if (EncodingService.LooksBinary(data))
            return ("", true, false);
        (string text, _) = EncodingService.Decode(data);
        bool truncated = fs.Length > DiffMaxBytes;
        if (truncated)
            text = text.TrimEnd('�');
        return (text, false, truncated);
    }

    /// <summary>
    /// 解决单个冲突文件：ours 取当前分支版本，theirs 取传入版本，both 取工作区冲突标记中的双方内容拼接。
    /// 解决后自动 git add 标记为已解决。
    /// </summary>
    public async Task<GitOperationResult> ResolveConflictAsync(string repoRoot, string path, string resolution)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new GitOperationResult { Ok = false, Message = "文件路径为空" };
        if (resolution is not ("ours" or "theirs" or "both"))
            return new GitOperationResult { Ok = false, Message = "冲突解决方式不合法" };

        string fullPath;
        try { fullPath = WorkspaceFileService.ResolvePath(repoRoot, path); }
        catch (Exception ex) { return new GitOperationResult { Ok = false, Message = ex.Message }; }

        if (resolution is "ours" or "theirs")
        {
            GitCliResult checkout = await GitCli.RunAsync(repoRoot, ["checkout", $"--{resolution}", "--", path]);
            if (!checkout.Success)
                return ToResult(checkout);
        }
        else
        {
            try
            {
                byte[] bytes = await File.ReadAllBytesAsync(fullPath);
                (string text, string encoding) = EncodingService.Decode(bytes);
                string? merged = MergeBothConflictSides(text);
                if (merged is null)
                    return new GitOperationResult { Ok = false, Message = "文件中未找到冲突标记" };
                await File.WriteAllBytesAsync(fullPath, EncodingService.Encode(merged, encoding));
            }
            catch (Exception ex)
            {
                return new GitOperationResult { Ok = false, Message = ex.Message };
            }
        }

        GitCliResult add = await GitCli.RunAsync(repoRoot, ["add", "--", path]);
        return ToResult(add);
    }

    /// <summary>读取冲突文件的三方内容（base / ours / theirs）与当前工作区内容，供合并编辑器使用。</summary>
    public async Task<GitConflictFile> GetConflictFileAsync(string repoRoot, string path)
    {
        var result = new GitConflictFile { Path = path };
        if (string.IsNullOrWhiteSpace(path))
            return result;
        try
        {
            _ = WorkspaceFileService.ResolvePath(repoRoot, path);
        }
        catch
        {
            return result;
        }

        (string baseText, bool baseBinary, _, bool baseExists) = await ShowAsync(repoRoot, $":1:{path}");
        (string oursText, bool oursBinary, _, bool oursExists) = await ShowAsync(repoRoot, $":2:{path}");
        (string theirsText, bool theirsBinary, _, bool theirsExists) = await ShowAsync(repoRoot, $":3:{path}");
        (string workingText, bool workingBinary, _) = ReadWorkingFile(repoRoot, path);

        result.Base = baseText;
        result.Ours = oursText;
        result.Theirs = theirsText;
        result.Working = workingText;
        result.HasBase = baseExists;
        result.HasOurs = oursExists;
        result.HasTheirs = theirsExists;
        result.IsBinary = baseBinary || oursBinary || theirsBinary || workingBinary;
        return result;
    }

    /// <summary>写入合并结果并 git add 标记冲突已解决，保留原文件的编码与换行风格。</summary>
    public async Task<GitOperationResult> SaveConflictResolutionAsync(string repoRoot, string path, string content)
    {
        if (string.IsNullOrWhiteSpace(path))
            return new GitOperationResult { Ok = false, Message = "文件路径为空" };
        string fullPath;
        try
        {
            fullPath = WorkspaceFileService.ResolvePath(repoRoot, path);
        }
        catch (Exception ex)
        {
            return new GitOperationResult { Ok = false, Message = ex.Message };
        }

        try
        {
            string encoding = "utf-8";
            string eol = "lf";
            if (File.Exists(fullPath))
            {
                byte[] existing = await File.ReadAllBytesAsync(fullPath);
                (string existingText, string detected) = EncodingService.Decode(existing);
                encoding = detected;
                eol = EncodingService.DetectEol(existingText);
            }
            string normalized = EncodingService.NormalizeEol(content ?? "", eol);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(fullPath, EncodingService.Encode(normalized, encoding));
        }
        catch (Exception ex)
        {
            return new GitOperationResult { Ok = false, Message = ex.Message };
        }

        GitCliResult add = await GitCli.RunAsync(repoRoot, ["add", "--", path]);
        return ToResult(add);
    }

    private static string? MergeBothConflictSides(string text)
    {
        string[] lines = text.Split('\n');
        var output = new List<string>();
        bool found = false;
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].TrimEnd('\r');
            if (!trimmed.StartsWith("<<<<<<<", StringComparison.Ordinal))
            {
                output.Add(lines[i]);
                continue;
            }
            var ours = new List<string>();
            var theirs = new List<string>();
            i++;
            while (i < lines.Length)
            {
                string current = lines[i].TrimEnd('\r');
                if (current.StartsWith("=======", StringComparison.Ordinal) ||
                    current.StartsWith("|||||||", StringComparison.Ordinal))
                    break;
                ours.Add(lines[i]);
                i++;
            }
            if (i < lines.Length && lines[i].TrimEnd('\r').StartsWith("|||||||", StringComparison.Ordinal))
            {
                // diff3 风格的 base 段直接跳过
                i++;
                while (i < lines.Length && !lines[i].TrimEnd('\r').StartsWith("=======", StringComparison.Ordinal))
                    i++;
            }
            if (i >= lines.Length)
                return null;
            i++;
            while (i < lines.Length && !lines[i].TrimEnd('\r').StartsWith(">>>>>>>", StringComparison.Ordinal))
            {
                theirs.Add(lines[i]);
                i++;
            }
            if (i >= lines.Length)
                return null;
            output.AddRange(ours);
            output.AddRange(theirs);
            found = true;
        }
        return found ? string.Join('\n', output) : null;
    }

    /// <summary>读取指定行号的 blame 信息（作者、时间、提交摘要）。</summary>
    public async Task<GitBlameLine> GetBlameLineAsync(string repoRoot, string path, int line)
    {
        if (string.IsNullOrWhiteSpace(path) || line < 1)
            return new GitBlameLine();
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["blame", "-L", $"{line},{line}", "--porcelain", "--", path], timeoutMs: 10000);
        if (!result.Success)
            return new GitBlameLine();
        var blame = new GitBlameLine();
        string[] lines = result.StdOut.Split('\n');
        if (lines.Length == 0)
            return blame;
        string header = lines[0].TrimEnd('\r');
        int space = header.IndexOf(' ');
        blame.Sha = space > 0 ? header[..space] : header;
        long time = 0;
        foreach (string raw in lines.Skip(1))
        {
            string current = raw.TrimEnd('\r');
            if (current.StartsWith('\t'))
                break;
            if (current.StartsWith("author ", StringComparison.Ordinal))
                blame.Author = current[7..];
            else if (current.StartsWith("author-time ", StringComparison.Ordinal) && long.TryParse(current[12..], out long seconds))
                time = seconds;
            else if (current.StartsWith("summary ", StringComparison.Ordinal))
                blame.Summary = current[8..];
        }
        if (time > 0)
            blame.Date = DateTimeOffset.FromUnixTimeSeconds(time).ToLocalTime().ToString("o");
        return blame;
    }

    /// <summary>将指定路径追加到仓库根目录的 .gitignore（根锚定、去重）。</summary>
    public async Task<GitOperationResult> IgnorePathsAsync(string repoRoot, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
            return Ok();
        string gitignorePath = Path.Combine(repoRoot, ".gitignore");
        try
        {
            var additions = new List<string>();
            foreach (string raw in paths)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                _ = WorkspaceFileService.ResolvePath(repoRoot, raw);
                string normalized = raw.Replace('\\', '/').TrimStart('/');
                if (normalized.Length == 0)
                    continue;
                string pattern = "/" + EscapeGitIgnore(normalized);
                if (!additions.Contains(pattern))
                    additions.Add(pattern);
            }
            if (additions.Count == 0)
                return new GitOperationResult { Ok = false, Message = "没有可忽略的路径" };

            string existing = "";
            string encoding = "utf-8";
            string eol = "lf";
            if (File.Exists(gitignorePath))
            {
                byte[] bytes = await File.ReadAllBytesAsync(gitignorePath);
                (string text, string detected) = EncodingService.Decode(bytes);
                existing = text;
                encoding = detected;
                eol = EncodingService.DetectEol(text);
            }

            var lines = existing.Length == 0
                ? new List<string>()
                : existing.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
            while (lines.Count > 0 && lines[^1].Length == 0)
                lines.RemoveAt(lines.Count - 1);
            var existingSet = new HashSet<string>(lines.Select(line => line.Trim()), StringComparer.Ordinal);
            foreach (string pattern in additions)
            {
                if (existingSet.Contains(pattern))
                    continue;
                lines.Add(pattern);
                existingSet.Add(pattern);
            }

            string combined = string.Join(eol == "crlf" ? "\r\n" : "\n", lines);
            if (!combined.EndsWith('\n'))
                combined += eol == "crlf" ? "\r\n" : "\n";
            await File.WriteAllBytesAsync(gitignorePath, EncodingService.Encode(combined, encoding));
            return Ok();
        }
        catch (Exception ex)
        {
            return new GitOperationResult { Ok = false, Message = ex.Message };
        }
    }

    private static string EscapeGitIgnore(string path)
    {
        var builder = new System.Text.StringBuilder(path.Length + 8);
        foreach (char c in path)
        {
            if (c is '\\' or '*' or '?' or '[' or ']' or '#' or '!')
                builder.Append('\\');
            builder.Append(c);
        }
        return builder.ToString().TrimEnd();
    }

    public async Task<GitOperationResult> InitAsync(string directory)
    {
        if (!Directory.Exists(directory))
            return new GitOperationResult { Ok = false, Message = "目录不存在" };
        GitCliResult result = await GitCli.RunAsync(directory, ["init"], timeoutMs: 15000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git init 超时" };
        return ToResult(result);
    }

    private static bool IsSafeDirectoryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        string trimmed = name.Trim();
        if (trimmed != name || trimmed.Length > 100 || trimmed is "." or "..")
            return false;
        if (trimmed.StartsWith('-') || trimmed.StartsWith('.'))
            return false;
        return trimmed.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0', '\n', '\r']) < 0;
    }

    /// <summary>将远端仓库克隆到工作空间下的指定目录。</summary>
    public async Task<GitOperationResult> CloneAsync(string workspaceRoot, string url, string directoryName)
    {
        if (!Directory.Exists(workspaceRoot))
            return new GitOperationResult { Ok = false, Message = "工作空间目录不存在" };
        if (!IsSafeDirectoryName(directoryName))
            return new GitOperationResult { Ok = false, Message = "目标目录名不合法" };
        string cleanUrl = (url ?? "").Trim();
        if (cleanUrl.Length == 0 || cleanUrl.StartsWith('-') || cleanUrl.Contains('\n') || cleanUrl.Contains('\r') || cleanUrl.Contains('\0'))
            return new GitOperationResult { Ok = false, Message = "仓库地址不合法" };
        string target = Path.Combine(workspaceRoot, directoryName);
        if (Directory.Exists(target) || File.Exists(target))
            return new GitOperationResult { Ok = false, Message = "目标目录已存在" };
        GitCliResult result = await GitCli.RunAsync(
            workspaceRoot, ["clone", "--", cleanUrl, target], timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git clone 超时" };
        return ToResult(result);
    }

    /// <summary>在保持当前仓库工作树的情况下，为工作空间内的新目录创建关联工作树与新分支。</summary>
    public async Task<GitOperationResult> CreateWorktreeAsync(
        string repoRoot, string workspaceRoot, string directoryName, string branch)
    {
        if (!IsSafeDirectoryName(directoryName))
            return new GitOperationResult { Ok = false, Message = "工作树目录名不合法" };
        if (!IsSafeRefName(branch))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        if (!Directory.Exists(workspaceRoot))
            return new GitOperationResult { Ok = false, Message = "工作空间目录不存在" };
        string target = Path.GetFullPath(Path.Combine(workspaceRoot, directoryName));
        string workspaceFull = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!target.StartsWith(workspaceFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return new GitOperationResult { Ok = false, Message = "工作树必须位于工作空间目录内" };
        if (Directory.Exists(target) || File.Exists(target))
            return new GitOperationResult { Ok = false, Message = "目标目录已存在" };
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["worktree", "add", "-b", branch.Trim(), target], timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git worktree add 超时" };
        return ToResult(result);
    }

    /// <summary>删除位于工作空间内的关联工作树（不能删除工作空间根目录本身）。</summary>
    public async Task<GitOperationResult> RemoveWorktreeAsync(string repoRoot, string workspaceRoot)
    {
        string workspaceFull = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string worktreeFull = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(worktreeFull, workspaceFull, StringComparison.OrdinalIgnoreCase))
            return new GitOperationResult { Ok = false, Message = "不能删除当前工作空间根目录所在的工作树" };
        if (!worktreeFull.StartsWith(workspaceFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return new GitOperationResult { Ok = false, Message = "只能删除位于工作空间目录内的工作树" };

        // 需要从主工作树执行 worktree remove，避免 Windows 下当前目录被占用导致删除失败
        string mainRoot = worktreeFull;
        GitCliResult list = await GitCli.RunAsync(
            worktreeFull, ["worktree", "list", "--porcelain"], timeoutMs: 10000);
        if (list.Success)
        {
            foreach (string raw in list.StdOut.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("worktree ", StringComparison.Ordinal))
                {
                    mainRoot = line[9..].Trim();
                    break;
                }
            }
        }
        if (string.Equals(Path.GetFullPath(mainRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), worktreeFull, StringComparison.OrdinalIgnoreCase))
            return new GitOperationResult { Ok = false, Message = "目标不是关联工作树，无法删除" };

        GitCliResult result = await GitCli.RunAsync(
            mainRoot, ["worktree", "remove", worktreeFull], timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git worktree remove 超时" };
        return ToResult(result);
    }

    /// <summary>读取当前生效的提交身份（user.name / user.email）。</summary>
    public async Task<GitIdentity> GetIdentityAsync(string repoRoot)
    {
        var identity = new GitIdentity();
        GitCliResult name = await GitCli.RunAsync(repoRoot, ["config", "--get", "user.name"], timeoutMs: 8000);
        if (name.Success)
            identity.Name = name.StdOut.Trim();
        GitCliResult email = await GitCli.RunAsync(repoRoot, ["config", "--get", "user.email"], timeoutMs: 8000);
        if (email.Success)
            identity.Email = email.StdOut.Trim();
        return identity;
    }

    /// <summary>写入提交身份；global 为 true 时写入全局 Git 配置，否则写入仓库本地配置。留空表示移除对应覆盖配置。</summary>
    public async Task<GitOperationResult> SetIdentityAsync(string repoRoot, string name, string email, bool global = false)
    {
        string cleanName = (name ?? "").Trim();
        string cleanEmail = (email ?? "").Trim();
        string scopeFlag = global ? "--global" : "--local";
        if (cleanName.Length > 200 || cleanEmail.Length > 200)
            return new GitOperationResult { Ok = false, Message = "名称或邮箱过长" };
        if (cleanName.Contains('\n') || cleanName.Contains('\r') || cleanEmail.Contains('\n') || cleanEmail.Contains('\r'))
            return new GitOperationResult { Ok = false, Message = "名称或邮箱不能包含换行" };
        if (cleanEmail.Length > 0 && (!cleanEmail.Contains('@') || cleanEmail.StartsWith('-')))
            return new GitOperationResult { Ok = false, Message = "邮箱格式不正确" };

        if (cleanName.Length > 0)
        {
            GitCliResult setName = await GitCli.RunAsync(
                repoRoot, ["config", scopeFlag, "user.name", cleanName], timeoutMs: 8000);
            if (!setName.Success)
                return ToResult(setName);
        }
        else if (!global)
        {
            await GitCli.RunAsync(repoRoot, ["config", "--local", "--unset-all", "user.name"], timeoutMs: 8000);
        }

        if (cleanEmail.Length > 0)
        {
            GitCliResult setEmail = await GitCli.RunAsync(
                repoRoot, ["config", scopeFlag, "user.email", cleanEmail], timeoutMs: 8000);
            if (!setEmail.Success)
                return ToResult(setEmail);
        }
        else if (!global)
        {
            await GitCli.RunAsync(repoRoot, ["config", "--local", "--unset-all", "user.email"], timeoutMs: 8000);
        }
        return Ok();
    }

    public async Task<List<GitRemote>> GetRemotesAsync(string repoRoot)
    {
        var remotes = new List<GitRemote>();
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["remote", "-v"], timeoutMs: 8000);
        if (!result.Success)
            return remotes;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string raw in result.StdOut.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length == 0)
                continue;
            int tab = line.IndexOf('\t');
            if (tab <= 0)
                continue;
            string name = line[..tab].Trim();
            string rest = line[(tab + 1)..];
            int space = rest.LastIndexOf(" (", StringComparison.Ordinal);
            string url = space > 0 ? rest[..space] : rest;
            // 优先展示 fetch 地址；同一 remote 只保留一条
            if (!seen.Add(name))
                continue;
            remotes.Add(new GitRemote { Name = name, Url = url });
        }
        return remotes;
    }

    public async Task<GitOperationResult> AddRemoteAsync(string repoRoot, string name, string url)
    {
        if (!IsSafeRemoteName(name))
            return new GitOperationResult { Ok = false, Message = "远端名称不合法" };
        string cleanUrl = (url ?? "").Trim();
        if (cleanUrl.Length == 0 || cleanUrl.StartsWith('-') || cleanUrl.Contains('\n') || cleanUrl.Contains('\0'))
            return new GitOperationResult { Ok = false, Message = "远端地址不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["remote", "add", name, cleanUrl], timeoutMs: 15000));
    }

    public async Task<GitOperationResult> RemoveRemoteAsync(string repoRoot, string name)
    {
        if (!IsSafeRemoteName(name))
            return new GitOperationResult { Ok = false, Message = "远端名称不合法" };
        return ToResult(await GitCli.RunAsync(repoRoot, ["remote", "remove", name], timeoutMs: 15000));
    }

    /// <summary>删除远端分支，name 形如 origin/feature。</summary>
    public async Task<GitOperationResult> DeleteRemoteBranchAsync(string repoRoot, string name)
    {
        string trimmed = (name ?? "").Trim();
        int slash = trimmed.IndexOf('/');
        if (slash <= 0)
            return new GitOperationResult { Ok = false, Message = "远端分支名不合法" };
        string remote = trimmed[..slash];
        string branch = trimmed[(slash + 1)..];
        if (!IsSafeRemoteName(remote) || !IsSafeRefName(branch))
            return new GitOperationResult { Ok = false, Message = "远端分支名不合法" };
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["push", remote, "--delete", branch], timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "删除远端分支超时" };
        return ToResult(result);
    }

    public async Task<GitOperationResult> DeleteRemoteTagAsync(string repoRoot, string remote, string tag)
    {
        if (!IsSafeRemoteName(remote) || !IsSafeRefName(tag))
            return new GitOperationResult { Ok = false, Message = "远端标签不合法" };
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["push", remote, $":refs/tags/{tag}"], timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "删除远端标签超时" };
        return ToResult(result);
    }

    /// <summary>从储藏创建并切换到新分支，同时弹出该储藏。</summary>
    public async Task<GitOperationResult> CreateBranchFromStashAsync(string repoRoot, string stashRef, string branch)
    {
        if (ValidateStashRef(stashRef) is null)
            return new GitOperationResult { Ok = false, Message = "储藏引用不合法" };
        if (!IsSafeRefName(branch))
            return new GitOperationResult { Ok = false, Message = "分支名不合法" };
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["stash", "branch", branch, stashRef], timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git stash branch 超时" };
        return ToResult(result);
    }

    /// <summary>初始化并更新所有子模块到父仓库记录的提交。</summary>
    public async Task<GitOperationResult> UpdateSubmodulesAsync(string repoRoot, bool recursive = true)
    {
        var args = new List<string> { "submodule", "update", "--init" };
        if (recursive)
            args.Add("--recursive");
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 180000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "更新子模块超时" };
        return ToResult(result);
    }

    /// <summary>同步子模块的远端地址配置。</summary>
    public async Task<GitOperationResult> SyncSubmodulesAsync(string repoRoot, bool recursive = true)
    {
        var args = new List<string> { "submodule", "sync" };
        if (recursive)
            args.Add("--recursive");
        GitCliResult result = await GitCli.RunAsync(repoRoot, args, timeoutMs: 30000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "同步子模块地址超时" };
        return ToResult(result);
    }

    /// <summary>向当前仓库添加子模块；目录必须位于仓库与工作空间内。</summary>
    public async Task<GitOperationResult> AddSubmoduleAsync(
        string repoRoot, string workspaceRoot, string url, string directoryName)
    {
        if (!IsSafeDirectoryName(directoryName))
            return new GitOperationResult { Ok = false, Message = "子模块目录名不合法" };
        string cleanUrl = (url ?? "").Trim();
        if (cleanUrl.Length == 0 || cleanUrl.StartsWith('-') || cleanUrl.Contains('\n') || cleanUrl.Contains('\r') || cleanUrl.Contains('\0'))
            return new GitOperationResult { Ok = false, Message = "子模块地址不合法" };
        string repoFull = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string workspaceFull = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!repoFull.StartsWith(workspaceFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(repoFull, workspaceFull, StringComparison.OrdinalIgnoreCase))
            return new GitOperationResult { Ok = false, Message = "请将仓库根目录或仓库子目录作为工作空间后再添加子模块" };
        string target = Path.GetFullPath(Path.Combine(repoFull, directoryName));
        if (!target.StartsWith(repoFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return new GitOperationResult { Ok = false, Message = "子模块目录必须位于仓库目录内" };
        if (Directory.Exists(target) || File.Exists(target))
            return new GitOperationResult { Ok = false, Message = "目标目录已存在" };
        GitCliResult result = await GitCli.RunAsync(
            repoRoot,
            ["-c", "protocol.file.allow=always", "submodule", "add", "--", cleanUrl, directoryName],
            timeoutMs: 120000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git submodule add 超时" };
        return ToResult(result);
    }

    /// <summary>清理已经失效的工作树登记信息。</summary>
    public async Task<GitOperationResult> PruneWorktreesAsync(string repoRoot)
    {
        GitCliResult result = await GitCli.RunAsync(repoRoot, ["worktree", "prune"], timeoutMs: 15000);
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "git worktree prune 超时" };
        return ToResult(result);
    }

    /// <summary>将储藏中的单个文件恢复到工作区（会覆盖当前文件内容）。</summary>
    public async Task<GitOperationResult> RestoreStashFileAsync(string repoRoot, string stashRef, string path)
    {
        if (ValidateStashRef(stashRef) is null)
            return new GitOperationResult { Ok = false, Message = "储藏引用不合法" };
        if (string.IsNullOrWhiteSpace(path))
            return new GitOperationResult { Ok = false, Message = "文件路径为空" };
        try
        {
            _ = WorkspaceFileService.ResolvePath(repoRoot, path);
        }
        catch (Exception ex)
        {
            return new GitOperationResult { Ok = false, Message = ex.Message };
        }
        GitCliResult result = await GitCli.RunAsync(
            repoRoot, ["checkout", stashRef, "--", path], timeoutMs: 15000);
        if (!result.Success)
        {
            // 兼容未跟踪文件存放在第三个父提交中的旧版 Git 储藏布局
            result = await GitCli.RunAsync(
                repoRoot, ["checkout", $"{stashRef}^3", "--", path], timeoutMs: 15000);
        }
        if (result.TimedOut)
            return new GitOperationResult { Ok = false, Message = "恢复储藏文件超时" };
        return ToResult(result);
    }

    /// <summary>比较指定提交与其与 anotherRef 的合并基之间的差异（展示该提交分支自共同祖先以来的更改）。</summary>
    public async Task<GitCompareResult> CompareWithMergeBaseAsync(string repoRoot, string refName, string? anotherRef)
    {
        var empty = new GitCompareResult { Base = "", Target = refName };
        if (!IsSafeRefName(refName))
            return empty;
        string other = string.IsNullOrWhiteSpace(anotherRef) ? "HEAD" : anotherRef!.Trim();
        if (!IsSafeRefName(other))
            return empty;
        GitCliResult mergeBase = await GitCli.RunAsync(repoRoot, ["merge-base", refName, other], timeoutMs: 10000);
        if (!mergeBase.Success || string.IsNullOrWhiteSpace(mergeBase.StdOut))
            return empty;
        string baseSha = mergeBase.StdOut.Trim();
        GitCompareResult result = await CompareAsync(repoRoot, baseSha, refName).ConfigureAwait(false);
        result.Base = baseSha;
        result.Target = refName;
        return result;
    }

    /// <summary>比较两个引用之间的差异；target 为空表示与当前工作区比较。</summary>
    public async Task<GitCompareResult> CompareAsync(string repoRoot, string baseRef, string? targetRef)
    {
        var result = new GitCompareResult { Base = baseRef, Target = targetRef ?? "" };
        if (!IsSafeRefName(baseRef))
            return result;
        bool worktree = string.IsNullOrWhiteSpace(targetRef);
        string target = worktree ? "" : targetRef!.Trim();
        if (!worktree && !IsSafeRefName(target))
            return result;
        result.Target = target;

        var baseArgs = new List<string> { "diff", "--find-renames" };
        baseArgs.Add("--name-status");
        baseArgs.Add("-z");
        baseArgs.Add(baseRef);
        if (!worktree)
            baseArgs.Add(target);
        GitCliResult files = await GitCli.RunAsync(repoRoot, baseArgs, timeoutMs: 20000);
        if (files.Success)
            result.Files = GitLogParser.ParseNameStatus(files.StdOut);

        var numstatArgs = new List<string> { "diff", "--find-renames", "--numstat", "-z", baseRef };
        if (!worktree)
            numstatArgs.Add(target);
        GitCliResult numstat = await GitCli.RunAsync(repoRoot, numstatArgs, timeoutMs: 20000);
        if (numstat.Success)
        {
            Dictionary<string, (int? Additions, int? Deletions)> stats = GitLogParser.ParseNumStat(numstat.StdOut);
            foreach (GitCommitFile file in result.Files)
            {
                if (stats.TryGetValue(file.Path, out var value))
                {
                    file.Additions = value.Additions;
                    file.Deletions = value.Deletions;
                }
            }
        }
        return result;
    }

    public async Task<GitDiffResult> GetCompareFileDiffAsync(
        string repoRoot, string baseRef, string? targetRef, string path, string? origPath, string status)
    {
        var result = new GitDiffResult { Language = FileTypeDetector.DetectLanguage(path) };
        if (!IsSafeRefName(baseRef) || string.IsNullOrWhiteSpace(path))
            return result;
        bool worktree = string.IsNullOrWhiteSpace(targetRef);
        string target = worktree ? "" : targetRef!.Trim();
        if (!worktree && !IsSafeRefName(target))
            return result;
        try
        {
            _ = WorkspaceFileService.ResolvePath(repoRoot, path);
        }
        catch
        {
            return result;
        }
        string oldPath = string.IsNullOrEmpty(origPath) ? path : origPath;
        if (IsImagePath(path))
        {
            result.Language = "plaintext";
            result.IsBinary = true;
            result.OriginalImage = await ShowImageAsync(repoRoot, $"{baseRef}:{oldPath}", path).ConfigureAwait(false);
            result.ModifiedImage = worktree
                ? ReadWorkingImage(repoRoot, path)
                : await ShowImageAsync(repoRoot, $"{target}:{path}", path).ConfigureAwait(false);
            return result;
        }
        (string oldText, bool oldBinary, bool oldTruncated, _) = await ShowAsync(repoRoot, $"{baseRef}:{oldPath}");
        string newText;
        bool newBinary = false;
        bool newTruncated = false;
        if (worktree)
        {
            (newText, newBinary, newTruncated) = ReadWorkingFile(repoRoot, path);
        }
        else
        {
            (newText, newBinary, newTruncated, _) = await ShowAsync(repoRoot, $"{target}:{path}");
        }
        result.Original = oldText;
        result.Modified = newText;
        result.IsBinary = oldBinary || newBinary;
        result.Truncated = oldTruncated || newTruncated;
        return result;
    }

    private static bool IsSafeRemoteName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 100)
            return false;
        string trimmed = name.Trim();
        if (trimmed != name || trimmed.StartsWith('-'))
            return false;
        return trimmed.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-');
    }

    /// <summary>
    /// 发现工作空间内的 Git 仓库：工作空间所在仓库、一级子目录中的独立仓库 / 子模块 / 工作树。
    /// </summary>
    public async Task<List<GitRepositoryInfo>> GetRepositoriesAsync(string workspaceRoot)
    {
        var result = new List<GitRepositoryInfo>();
        if (!Directory.Exists(workspaceRoot))
            return result;
        string workspace = Path.GetFullPath(workspaceRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        async Task<bool> TryAddAsync(string directory)
        {
            if (result.Count >= 50)
                return false;
            GitCliResult top = await GitCli.RunAsync(directory, ["rev-parse", "--show-toplevel"], timeoutMs: 8000).ConfigureAwait(false);
            if (!top.Success || string.IsNullOrWhiteSpace(top.StdOut))
                return false;
            string root;
            try { root = Path.GetFullPath(top.StdOut.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return false; }
            if (!seen.Add(root))
                return false;
            string name = Path.GetFileName(root);
            if (string.IsNullOrEmpty(name))
                name = root;
            string relative;
            try { relative = Path.GetRelativePath(workspace, root); }
            catch { relative = root; }
            result.Add(new GitRepositoryInfo
            {
                Root = root,
                Name = name,
                RelativePath = relative,
                Kind = DetectRepositoryKind(root),
            });
            return true;
        }

        await TryAddAsync(workspace).ConfigureAwait(false);

        // 扫描一级子目录中带 .git 标记的目录：独立仓库、子模块（.git 文件指向 modules）与工作树（指向 worktrees）
        try
        {
            foreach (string directory in Directory.EnumerateDirectories(workspace))
            {
                string name = Path.GetFileName(directory);
                if (name.Length == 0 || name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                    continue;
                string dotGit = Path.Combine(directory, ".git");
                if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
                    continue;
                await TryAddAsync(directory).ConfigureAwait(false);
            }
        }
        catch
        {
            // 目录无权限或读取失败时忽略
        }

        // 扫描已发现仓库的一级子目录，发现嵌套仓库与子模块（例如仓库作为工作空间子目录时）
        foreach (string repoRoot in result.Select(item => item.Root).ToList())
        {
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(repoRoot))
                {
                    string name = Path.GetFileName(directory);
                    if (name.Length == 0 || name.StartsWith('.') || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.Equals(directory, workspace, StringComparison.OrdinalIgnoreCase))
                        continue;
                    string dotGit = Path.Combine(directory, ".git");
                    if (!Directory.Exists(dotGit) && !File.Exists(dotGit))
                        continue;
                    await TryAddAsync(directory).ConfigureAwait(false);
                }
            }
            catch
            {
                // 忽略无权限或读取失败的目录
            }
        }

        // 主仓库位于工作空间内时排在最前，其余按相对路径排序
        result.Sort((a, b) =>
        {
            bool aMain = string.Equals(a.Root, workspace, StringComparison.OrdinalIgnoreCase);
            bool bMain = string.Equals(b.Root, workspace, StringComparison.OrdinalIgnoreCase);
            if (aMain != bMain) return aMain ? -1 : 1;
            return string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase);
        });
        return result;
    }

    private static string DetectRepositoryKind(string root)
    {
        string dotGit = Path.Combine(root, ".git");
        if (Directory.Exists(dotGit))
            return "repository";
        if (File.Exists(dotGit))
        {
            try
            {
                string? first = File.ReadLines(dotGit).FirstOrDefault();
                if (first is not null && first.StartsWith("gitdir:", StringComparison.OrdinalIgnoreCase))
                {
                    string target = first[7..].Trim().Replace('\\', '/');
                    if (target.Contains("/worktrees/", StringComparison.OrdinalIgnoreCase))
                        return "worktree";
                    if (target.Contains("/modules/", StringComparison.OrdinalIgnoreCase))
                        return "submodule";
                }
            }
            catch
            {
                // 读取 .git 指针失败时按普通仓库处理
            }
            return "repository";
        }
        return "repository";
    }

    private static bool IsSafeRefName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        string trimmed = name.Trim();
        return trimmed == name && !trimmed.StartsWith('-') && !trimmed.Contains('\0') && !trimmed.Contains('\n');
    }

    private static bool IsSafeSha(string sha)
    {
        if (string.IsNullOrWhiteSpace(sha) || sha.Length > 40)
            return false;
        return sha.All(c => char.IsAsciiHexDigit(c));
    }

    private static string CleanMessage(GitCliResult result)
    {
        if (result.TimedOut)
            return "git 执行超时";
        string text = (result.StdErr + "\n" + result.StdOut).Trim();
        return string.IsNullOrWhiteSpace(text) ? (result.Success ? "" : "git 执行失败") : text;
    }

    private static GitOperationResult ToResult(GitCliResult result)
    {
        if (result.Success)
            return Ok();
        return new GitOperationResult { Ok = false, Message = CleanMessage(result) };
    }

    private static GitOperationResult Ok() => new() { Ok = true, Message = "" };
}
