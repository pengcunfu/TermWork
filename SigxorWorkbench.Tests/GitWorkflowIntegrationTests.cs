using System.Text;
using SigxorWorkbench.Core.Git.Models;
using SigxorWorkbench.Core.Git.Services;

namespace SigxorWorkbench.Tests;

/// <summary>覆盖操作状态检测、继续/中止、提交选项、忽略规则、远端与图谱分页等完整 Git 流程。</summary>
public class GitWorkflowIntegrationTests : IDisposable
{
    private readonly string _dir;
    private readonly GitService _git = new();

    public GitWorkflowIntegrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "sigxorworkbench-git-workflow-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir))
            {
                foreach (string file in Directory.GetFiles(_dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(_dir, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结果
        }
    }

    private async Task RunAsync(params string[] args)
    {
        GitCliResult result = await GitCli.RunAsync(_dir, args);
        Assert.True(result.Success, $"git {string.Join(' ', args)} 失败：{result.StdErr}");
    }

    private async Task InitRepoAsync()
    {
        await RunAsync("init", "-q");
        await RunAsync("config", "user.email", "test@example.com");
        await RunAsync("config", "user.name", "测试用户");
        await RunAsync("config", "core.autocrlf", "false");
    }

    private void Write(string relative, string content)
    {
        string full = Path.Combine(_dir, relative);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(full, content, new UTF8Encoding(false));
    }

    [Fact]
    public async Task Commit_StageAll_Undo_Signoff_And_DetailStats()
    {
        await InitRepoAsync();
        Write("a.txt", "one\n");
        Write("dir/b.txt", "two\n");

        GitOperationResult first = await _git.CommitAsync(_dir, "首次提交", stageAll: true, signoff: true);
        Assert.True(first.Ok, first.Message);

        GitStatus status = await _git.GetStatusAsync(_dir);
        Assert.True(status.IsRepo);
        Assert.True(status.HasHead);
        Assert.Empty(status.Files);

        GitCliResult log = await GitCli.RunAsync(_dir, ["log", "-1", "--format=%B"]);
        Assert.Contains("Signed-off-by:", log.StdOut);

        List<GitCommit> commits = await _git.GetLogAsync(_dir);
        Assert.Single(commits);
        GitCommitDetail detail = await _git.GetCommitDetailAsync(_dir, commits[0].Sha);
        Assert.Equal(2, detail.Files.Count);
        Assert.All(detail.Files, file =>
        {
            Assert.Equal(1, file.Additions);
            Assert.Equal(0, file.Deletions);
        });

        // 第二次提交后撤销，应保留暂存区内容并把 HEAD 退回上一个提交
        Write("a.txt", "one changed\n");
        GitOperationResult staged = await _git.StageAsync(_dir, ["a.txt"]);
        Assert.True(staged.Ok, staged.Message);
        GitOperationResult second = await _git.CommitAsync(_dir, "第二次提交");
        Assert.True(second.Ok, second.Message);

        GitOperationResult undo = await _git.UndoLastCommitAsync(_dir);
        Assert.True(undo.Ok, undo.Message);
        GitStatus afterUndo = await _git.GetStatusAsync(_dir);
        Assert.Single(afterUndo.Files);
        Assert.True(afterUndo.Files[0].Staged);
        Assert.Equal("a.txt", afterUndo.Files[0].Path);
        Assert.Single(await _git.GetLogAsync(_dir));
    }

    [Fact]
    public async Task MergeConflict_Detected_Continued_WithCustomMessage()
    {
        await InitRepoAsync();
        Write("f.txt", "base\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);
        GitCliResult head = await GitCli.RunAsync(_dir, ["rev-parse", "--abbrev-ref", "HEAD"]);
        string mainBranch = head.StdOut.Trim();
        await RunAsync("switch", "-c", "side");
        Write("f.txt", "side\n");
        await _git.CommitAsync(_dir, "side", stageAll: true);
        await RunAsync("switch", mainBranch);

        Write("f.txt", "main\n");
        await _git.CommitAsync(_dir, "main", stageAll: true);

        GitOperationResult merge = await _git.MergeBranchAsync(_dir, "side");
        Assert.False(merge.Ok);

        GitStatus conflictStatus = await _git.GetStatusAsync(_dir);
        Assert.Equal("merge", conflictStatus.Operation);
        Assert.False(string.IsNullOrEmpty(conflictStatus.MergeMessage));
        Assert.Contains(conflictStatus.Files, file => file.Conflicted && file.Path == "f.txt");

        GitOperationResult resolve = await _git.ResolveConflictAsync(_dir, "f.txt", "both");
        Assert.True(resolve.Ok, resolve.Message);

        GitOperationResult cont = await _git.ContinueOperationAsync(_dir, "merge", "自定义合并信息");
        Assert.True(cont.Ok, cont.Message);

        GitStatus done = await _git.GetStatusAsync(_dir);
        Assert.Equal("", done.Operation);
        GitCliResult subject = await GitCli.RunAsync(_dir, ["log", "-1", "--format=%s"]);
        Assert.Equal("自定义合并信息", subject.StdOut.Trim());
    }

    [Fact]
    public async Task OperationState_RebaseDetected_AndAborted()
    {
        await InitRepoAsync();
        Write("f.txt", "base\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);
        await RunAsync("branch", "-M", "main");
        await RunAsync("switch", "-c", "side");
        Write("f.txt", "side\n");
        await _git.CommitAsync(_dir, "side", stageAll: true);
        await RunAsync("switch", "main");
        Write("f.txt", "main\n");
        await _git.CommitAsync(_dir, "main", stageAll: true);
        await RunAsync("switch", "side");

        GitOperationResult rebase = await _git.RebaseAsync(_dir, "main");
        Assert.False(rebase.Ok);

        GitStatus status = await _git.GetStatusAsync(_dir);
        Assert.Equal("rebase", status.Operation);
        Assert.NotEmpty(status.OperationDetail);

        GitOperationResult abort = await _git.AbortOperationAsync(_dir, "rebase");
        Assert.True(abort.Ok, abort.Message);
        GitStatus afterAbort = await _git.GetStatusAsync(_dir);
        Assert.Equal("", afterAbort.Operation);
        GitCliResult branch = await GitCli.RunAsync(_dir, ["rev-parse", "--abbrev-ref", "HEAD"]);
        Assert.Equal("side", branch.StdOut.Trim());
    }

    [Fact]
    public async Task IgnorePaths_AppendsRootAnchoredPatterns_WithoutDuplicates()
    {
        await InitRepoAsync();
        Write("a.txt", "a\n");
        Write("dir/b.txt", "b\n");
        await _git.CommitAsync(_dir, "init", stageAll: true);
        Write("untracked.txt", "x\n");
        Write("dir/new.txt", "y\n");

        GitOperationResult first = await _git.IgnorePathsAsync(_dir, ["untracked.txt", "dir/new.txt"]);
        Assert.True(first.Ok, first.Message);
        GitOperationResult second = await _git.IgnorePathsAsync(_dir, ["untracked.txt"]);
        Assert.True(second.Ok, second.Message);

        string content = File.ReadAllText(Path.Combine(_dir, ".gitignore"));
        string[] lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Contains("/untracked.txt", lines);
        Assert.Contains("/dir/new.txt", lines);
        Assert.DoesNotContain("\r", content);
    }

    [Fact]
    public async Task StashDetail_ListsFiles_And_FileDiff()
    {
        await InitRepoAsync();
        Write("a.txt", "old\n");
        Write("b.txt", "keep\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);

        Write("a.txt", "new\n");
        Write("u.txt", "untracked\n");
        GitOperationResult save = await _git.SaveStashAsync(_dir, "my stash", includeUntracked: true);
        Assert.True(save.Ok, save.Message);
        Assert.Empty((await _git.GetStatusAsync(_dir)).Files);

        List<GitStash> stashes = await _git.GetStashesAsync(_dir);
        GitStash stash = Assert.Single(stashes);
        GitStashDetail detail = await _git.GetStashDetailAsync(_dir, stash.Ref);
        Assert.Contains("my stash", detail.Stash.Message);
        Assert.Contains(detail.Files, f => f.Path == "a.txt" && f.Status == "M");
        Assert.Contains(detail.Files, f => f.Path == "u.txt" && f.Status == "A");

        GitDiffResult diff = await _git.GetStashFileDiffAsync(_dir, stash.Ref, "a.txt", null, "M");
        Assert.Equal("old\n", diff.Original.Replace("\r\n", "\n"));
        Assert.Equal("new\n", diff.Modified.Replace("\r\n", "\n"));
        GitDiffResult untrackedDiff = await _git.GetStashFileDiffAsync(_dir, stash.Ref, "u.txt", null, "A");
        Assert.Equal("untracked\n", untrackedDiff.Modified.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Graph_FilterByRef_And_MessageSearch()
    {
        await InitRepoAsync();
        Write("a.txt", "0\n");
        await _git.CommitAsync(_dir, "base commit", stageAll: true);
        GitCliResult head = await GitCli.RunAsync(_dir, ["rev-parse", "--abbrev-ref", "HEAD"]);
        string mainBranch = head.StdOut.Trim();
        await RunAsync("switch", "-c", "side");
        Write("b.txt", "beta\n");
        await _git.CommitAsync(_dir, "beta feature", stageAll: true);
        await RunAsync("switch", mainBranch);
        Write("c.txt", "alpha\n");
        await _git.CommitAsync(_dir, "alpha main change", stageAll: true);

        List<GitCommit> sideCommits = await _git.GetGraphAsync(_dir, refs: ["side"]);
        Assert.Contains(sideCommits, c => c.Subject == "beta feature");
        Assert.DoesNotContain(sideCommits, c => c.Subject == "alpha main change");

        List<GitCommit> alpha = await _git.GetGraphAsync(_dir, search: "alpha");
        GitCommit alphaCommit = Assert.Single(alpha);
        Assert.Equal("alpha main change", alphaCommit.Subject);

        List<GitCommit> none = await _git.GetGraphAsync(_dir, search: "no-such-subject");
        Assert.Empty(none);
    }

    [Fact]
    public async Task Repositories_DiscoverNestedRepo_And_Worktree()
    {
        await InitRepoAsync();
        Write("a.txt", "root\n");
        await _git.CommitAsync(_dir, "root", stageAll: true);
        await RunAsync("worktree", "add", "-q", Path.Combine(_dir, "wt"), "-b", "wt-branch");

        string nested = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(nested);
        await GitCli.RunAsync(nested, ["init", "-q"]);
        await GitCli.RunAsync(nested, ["config", "user.email", "test@example.com"]);
        await GitCli.RunAsync(nested, ["config", "user.name", "测试用户"]);
        File.WriteAllText(Path.Combine(nested, "x.txt"), "x\n", new UTF8Encoding(false));
        await GitCli.RunAsync(nested, ["add", "-A"]);
        await GitCli.RunAsync(nested, ["commit", "-q", "-m", "nested"]);

        List<GitRepositoryInfo> repos = await _git.GetRepositoriesAsync(_dir);
        Assert.Contains(repos, r => r.Name == Path.GetFileName(_dir) && r.Kind == "repository");
        Assert.Contains(repos, r => r.RelativePath == "sub" && r.Kind == "repository");
        Assert.Contains(repos, r => r.RelativePath == "wt" && r.Kind == "worktree");

        // 工作空间本身不是仓库时也能发现其中的子仓库
        string container = Path.Combine(Path.GetTempPath(), "sigxorworkbench-git-container-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(container);
        try
        {
            await RunAsync("clone", "-q", _dir, Path.Combine(container, "project"));
            List<GitRepositoryInfo> found = await _git.GetRepositoriesAsync(container);
            GitRepositoryInfo project = Assert.Single(found);
            Assert.Equal("project", project.RelativePath);
        }
        finally
        {
            try { Directory.Delete(container, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Commit_EmptyAndNoVerify()
    {
        await InitRepoAsync();
        Write("a.txt", "a\n");
        await _git.CommitAsync(_dir, "first", stageAll: true);
        GitOperationResult empty = await _git.CommitAsync(_dir, "empty commit", allowEmpty: true);
        Assert.True(empty.Ok, empty.Message);
        Assert.Equal(2, (await _git.GetLogAsync(_dir)).Count);

        Write("a.txt", "b\n");
        await _git.StageAsync(_dir, ["a.txt"]);
        GitOperationResult noVerify = await _git.CommitAsync(_dir, "skip hooks", noVerify: true);
        Assert.True(noVerify.Ok, noVerify.Message);
        Assert.Equal(3, (await _git.GetLogAsync(_dir)).Count);
    }

    [Fact]
    public async Task ImageDiff_ReturnsDataUrls_ForWorkingStagedAndCommit()
    {
        await InitRepoAsync();
        byte[] first = [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03];
        byte[] second = [0x89, 0x50, 0x4E, 0x47, 0x04, 0x05, 0x06];
        File.WriteAllBytes(Path.Combine(_dir, "pic.png"), first);
        await _git.CommitAsync(_dir, "add image", stageAll: true);

        File.WriteAllBytes(Path.Combine(_dir, "pic.png"), second);
        GitDiffResult unstaged = await _git.GetDiffAsync(_dir, "pic.png", null, staged: false, untracked: false);
        Assert.True(unstaged.IsBinary);
        Assert.StartsWith("data:image/png;base64,", unstaged.OriginalImage);
        Assert.StartsWith("data:image/png;base64,", unstaged.ModifiedImage);
        Assert.NotEqual(unstaged.OriginalImage, unstaged.ModifiedImage);

        GitDiffResult headDiff = await _git.GetHeadDiffAsync(_dir, "pic.png");
        Assert.NotNull(headDiff.ModifiedImage);

        await _git.StageAsync(_dir, ["pic.png"]);
        GitDiffResult staged = await _git.GetDiffAsync(_dir, "pic.png", null, staged: true, untracked: false);
        Assert.NotNull(staged.OriginalImage);
        Assert.NotNull(staged.ModifiedImage);
        await _git.CommitAsync(_dir, "update image");
        GitCommit commit = (await _git.GetLogAsync(_dir))[0];
        GitDiffResult commitDiff = await _git.GetCommitFileDiffAsync(_dir, commit.Sha, "pic.png", null, "M");
        Assert.StartsWith("data:image/png;base64,", commitDiff.OriginalImage);
        Assert.StartsWith("data:image/png;base64,", commitDiff.ModifiedImage);

        File.WriteAllBytes(Path.Combine(_dir, "new.png"), first);
        GitDiffResult untracked = await _git.GetDiffAsync(_dir, "new.png", null, staged: false, untracked: true);
        Assert.Null(untracked.OriginalImage);
        Assert.NotNull(untracked.ModifiedImage);
    }

    [Fact]
    public async Task CreateTag_AnnotatedMessage_And_Identity()
    {
        await InitRepoAsync();
        Write("a.txt", "a\n");
        await _git.CommitAsync(_dir, "init", stageAll: true);

        GitOperationResult tag = await _git.CreateTagAsync(_dir, "v1.0", message: "正式发布");
        Assert.True(tag.Ok, tag.Message);
        GitCliResult contents = await GitCli.RunAsync(_dir, ["for-each-ref", "--format=%(contents)", "refs/tags/v1.0"]);
        Assert.Contains("正式发布", contents.StdOut);
        GitCliResult type = await GitCli.RunAsync(_dir, ["cat-file", "-t", "v1.0"]);
        Assert.Equal("tag", type.StdOut.Trim());

        GitIdentity identity = await _git.GetIdentityAsync(_dir);
        Assert.Equal("测试用户", identity.Name);
        Assert.Equal("test@example.com", identity.Email);
        GitOperationResult set = await _git.SetIdentityAsync(_dir, "新名字", "new@example.com");
        Assert.True(set.Ok, set.Message);
        GitIdentity updated = await _git.GetIdentityAsync(_dir);
        Assert.Equal("新名字", updated.Name);
        Assert.Equal("new@example.com", updated.Email);
    }

    [Fact]
    public async Task UnstagedHunks_Available_ForStagedRename()
    {
        await InitRepoAsync();
        Write("old.txt", "line 1\nline 2\nline 3\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);
        await RunAsync("mv", "old.txt", "new.txt");
        Write("new.txt", "line 1\nline 2 changed\nline 3\n");
        GitDiffResult diff = await _git.GetDiffAsync(_dir, "new.txt", "old.txt", staged: false, untracked: false);
        Assert.Single(diff.Hunks);
        Assert.Contains(diff.Hunks[0].Lines, line => line.Kind == "add" && line.Text == "line 2 changed");
    }

    [Fact]
    public async Task CloneRepository_And_WorktreeLifecycle()
    {
        string workspace = Path.Combine(_dir, "workspace");
        string source = Path.Combine(_dir, "source");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(source);
        await GitCli.RunAsync(source, ["init", "-q"]);
        await GitCli.RunAsync(source, ["config", "user.email", "test@example.com"]);
        await GitCli.RunAsync(source, ["config", "user.name", "测试用户"]);
        File.WriteAllText(Path.Combine(source, "a.txt"), "a\n", new UTF8Encoding(false));
        await GitCli.RunAsync(source, ["add", "-A"]);
        await GitCli.RunAsync(source, ["commit", "-q", "-m", "init"]);

        GitOperationResult clone = await _git.CloneAsync(workspace, source, "cloned");
        Assert.True(clone.Ok, clone.Message);
        List<GitRepositoryInfo> repos = await _git.GetRepositoriesAsync(workspace);
        Assert.Contains(repos, r => r.RelativePath == "cloned" && r.Kind == "repository");

        GitOperationResult duplicate = await _git.CloneAsync(workspace, source, "cloned");
        Assert.False(duplicate.Ok);

        string baseRepo = Path.Combine(workspace, "base");
        Directory.CreateDirectory(baseRepo);
        await GitCli.RunAsync(baseRepo, ["init", "-q"]);
        await GitCli.RunAsync(baseRepo, ["config", "user.email", "test@example.com"]);
        await GitCli.RunAsync(baseRepo, ["config", "user.name", "测试用户"]);
        File.WriteAllText(Path.Combine(baseRepo, "b.txt"), "b\n", new UTF8Encoding(false));
        await GitCli.RunAsync(baseRepo, ["add", "-A"]);
        await GitCli.RunAsync(baseRepo, ["commit", "-q", "-m", "base"]);

        GitOperationResult invalid = await _git.CreateWorktreeAsync(baseRepo, workspace, "../escape", "wt-branch");
        Assert.False(invalid.Ok);

        GitOperationResult create = await _git.CreateWorktreeAsync(baseRepo, workspace, "wt1", "wt-branch");
        Assert.True(create.Ok, create.Message);
        string wtPath = Path.Combine(workspace, "wt1");
        Assert.True(Directory.Exists(wtPath));
        List<GitRepositoryInfo> afterCreate = await _git.GetRepositoriesAsync(workspace);
        Assert.Contains(afterCreate, r => r.RelativePath == "wt1" && r.Kind == "worktree");

        GitOperationResult remove = await _git.RemoveWorktreeAsync(wtPath, workspace);
        Assert.True(remove.Ok, remove.Message);
        Assert.False(Directory.Exists(wtPath));
        List<GitRepositoryInfo> afterRemove = await _git.GetRepositoriesAsync(workspace);
        Assert.DoesNotContain(afterRemove, r => r.RelativePath == "wt1");
    }

    [Fact]
    public async Task CompareRefs_And_WorkingTree()
    {
        await InitRepoAsync();
        Write("a.txt", "one\n");
        Write("b.txt", "keep\n");
        await _git.CommitAsync(_dir, "c1", stageAll: true);
        string c1 = (await _git.GetLogAsync(_dir))[0].Sha;

        Write("a.txt", "two\n");
        Write("c.txt", "new\n");
        await _git.CommitAsync(_dir, "c2", stageAll: true);
        string c2 = (await _git.GetLogAsync(_dir))[0].Sha;

        GitCompareResult compare = await _git.CompareAsync(_dir, c1, c2);
        Assert.Equal(c1, compare.Base);
        Assert.Equal(c2, compare.Target);
        Assert.Contains(compare.Files, f => f.Path == "a.txt" && f.Status == "M");
        Assert.Contains(compare.Files, f => f.Path == "c.txt" && f.Status == "A");
        Assert.DoesNotContain(compare.Files, f => f.Path == "b.txt");

        GitDiffResult fileDiff = await _git.GetCompareFileDiffAsync(_dir, c1, c2, "a.txt", null, "M");
        Assert.Equal("one\n", fileDiff.Original.Replace("\r\n", "\n"));
        Assert.Equal("two\n", fileDiff.Modified.Replace("\r\n", "\n"));

        // 与工作区比较：未提交的修改也应出现在结果中
        Write("a.txt", "working\n");
        GitCompareResult working = await _git.CompareAsync(_dir, c2, null);
        Assert.Contains(working.Files, f => f.Path == "a.txt" && f.Status == "M");
        GitDiffResult workingDiff = await _git.GetCompareFileDiffAsync(_dir, c2, null, "a.txt", null, "M");
        Assert.Equal("working\n", workingDiff.Modified.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task StashBranch_CreatesBranchAndPopsStash()
    {
        await InitRepoAsync();
        Write("a.txt", "base\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);
        Write("a.txt", "changed\n");
        GitOperationResult save = await _git.SaveStashAsync(_dir, "work in progress", includeUntracked: false);
        Assert.True(save.Ok, save.Message);
        GitStash stash = Assert.Single(await _git.GetStashesAsync(_dir));

        GitOperationResult branch = await _git.CreateBranchFromStashAsync(_dir, stash.Ref, "from-stash");
        Assert.True(branch.Ok, branch.Message);
        GitStatus status = await _git.GetStatusAsync(_dir);
        Assert.Equal("from-stash", status.Branch);
        Assert.Empty(await _git.GetStashesAsync(_dir));
        Assert.Equal("changed\n", File.ReadAllText(Path.Combine(_dir, "a.txt")).Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task UndoRootCommit_And_SubmoduleUpdate()
    {
        await InitRepoAsync();
        Write("a.txt", "a\n");
        await _git.CommitAsync(_dir, "root", stageAll: true);
        GitOperationResult undo = await _git.UndoLastCommitAsync(_dir);
        Assert.True(undo.Ok, undo.Message);
        GitStatus status = await _git.GetStatusAsync(_dir);
        Assert.False(status.HasHead);
        Assert.Contains(status.Files, f => f.Path == "a.txt" && f.Staged);

        GitOperationResult submodules = await _git.UpdateSubmodulesAsync(_dir, recursive: true);
        Assert.True(submodules.Ok, submodules.Message);
    }

    [Fact]
    public async Task Graph_RefsWithComma_And_MergeBaseCompare()
    {
        await InitRepoAsync();
        Write("a.txt", "base\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);
        GitCliResult head = await GitCli.RunAsync(_dir, ["rev-parse", "--abbrev-ref", "HEAD"]);
        string mainBranch = head.StdOut.Trim();
        await RunAsync("switch", "-c", "side");
        Write("a.txt", "side\n");
        await _git.CommitAsync(_dir, "side change", stageAll: true);
        string sideSha = (await _git.GetLogAsync(_dir))[0].Sha;
        await RunAsync("switch", mainBranch);
        Write("b.txt", "main\n");
        await _git.CommitAsync(_dir, "main change", stageAll: true);

        await RunAsync("branch", "feat,a", sideSha);
        List<GitCommit> graph = await _git.GetGraphAsync(_dir);
        GitCommit sideCommit = Assert.Single(graph, c => c.Sha == sideSha);
        Assert.Contains("feat,a", sideCommit.Refs);

        GitCompareResult mergeBaseCompare = await _git.CompareWithMergeBaseAsync(_dir, sideSha, "HEAD");
        Assert.NotEmpty(mergeBaseCompare.Base);
        Assert.Equal(sideSha, mergeBaseCompare.Target);
        Assert.Contains(mergeBaseCompare.Files, f => f.Path == "a.txt" && f.Status == "M");
        Assert.DoesNotContain(mergeBaseCompare.Files, f => f.Path == "b.txt");
    }

    [Fact]
    public async Task StashRestoreSingleFile_And_CommitTemplate()
    {
        await InitRepoAsync();
        Write("a.txt", "a-base\n");
        Write("b.txt", "b-base\n");
        await _git.CommitAsync(_dir, "base", stageAll: true);
        Write("a.txt", "a-stash\n");
        Write("b.txt", "b-stash\n");
        GitOperationResult save = await _git.SaveStashAsync(_dir, "partial", includeUntracked: false);
        Assert.True(save.Ok, save.Message);
        GitStash stash = Assert.Single(await _git.GetStashesAsync(_dir));

        GitOperationResult restore = await _git.RestoreStashFileAsync(_dir, stash.Ref, "a.txt");
        Assert.True(restore.Ok, restore.Message);
        Assert.Equal("a-stash\n", File.ReadAllText(Path.Combine(_dir, "a.txt")).Replace("\r\n", "\n"));
        Assert.Equal("b-base\n", File.ReadAllText(Path.Combine(_dir, "b.txt")).Replace("\r\n", "\n"));
        Assert.Single(await _git.GetStashesAsync(_dir));

        string templateFile = Path.Combine(_dir, "commit-template.txt");
        File.WriteAllText(templateFile, "type: \n\nbody\n", new UTF8Encoding(false));
        await RunAsync("config", "commit.template", templateFile);
        string template = await _git.GetCommitTemplateAsync(_dir);
        Assert.Equal("type: \n\nbody", template.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task Submodule_Add_And_Sync()
    {
        string workspace = Path.Combine(_dir, "workspace");
        string source = Path.Combine(_dir, "source");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(source);
        await GitCli.RunAsync(source, ["init", "-q"]);
        await GitCli.RunAsync(source, ["config", "user.email", "test@example.com"]);
        await GitCli.RunAsync(source, ["config", "user.name", "测试用户"]);
        File.WriteAllText(Path.Combine(source, "s.txt"), "s\n", new UTF8Encoding(false));
        await GitCli.RunAsync(source, ["add", "-A"]);
        await GitCli.RunAsync(source, ["commit", "-q", "-m", "init"]);

        await GitCli.RunAsync(workspace, ["init", "-q"]);
        await GitCli.RunAsync(workspace, ["config", "user.email", "test@example.com"]);
        await GitCli.RunAsync(workspace, ["config", "user.name", "测试用户"]);
        File.WriteAllText(Path.Combine(workspace, "m.txt"), "m\n", new UTF8Encoding(false));
        await GitCli.RunAsync(workspace, ["add", "-A"]);
        await GitCli.RunAsync(workspace, ["commit", "-q", "-m", "init"]);

        GitOperationResult add = await _git.AddSubmoduleAsync(workspace, workspace, source, "submod");
        Assert.True(add.Ok, add.Message);
        List<GitRepositoryInfo> repos = await _git.GetRepositoriesAsync(workspace);
        Assert.Contains(repos, r => r.RelativePath == "submod" && r.Kind == "submodule");
        GitOperationResult sync = await _git.SyncSubmodulesAsync(workspace);
        Assert.True(sync.Ok, sync.Message);

        GitOperationResult escape = await _git.AddSubmoduleAsync(workspace, workspace, source, "../bad");
        Assert.False(escape.Ok);
    }

    [Fact]
    public async Task Refs_Remotes_GraphPaging_And_TagAtCommit()
    {
        await InitRepoAsync();
        Write("a.txt", "1\n");
        await _git.CommitAsync(_dir, "c1", stageAll: true);
        Write("a.txt", "2\n");
        await _git.CommitAsync(_dir, "c2", stageAll: true);
        Write("a.txt", "3\n");
        await _git.CommitAsync(_dir, "c3", stageAll: true);

        List<GitCommit> page1 = await _git.GetGraphAsync(_dir, limit: 2, skip: 0);
        List<GitCommit> page2 = await _git.GetGraphAsync(_dir, limit: 2, skip: 2);
        Assert.Equal(2, page1.Count);
        Assert.Single(page2);
        Assert.DoesNotContain(page2[0].Sha, page1.Select(c => c.Sha));

        string olderSha = page2[0].Sha;
        GitOperationResult tag = await _git.CreateTagAsync(_dir, "v1", olderSha);
        Assert.True(tag.Ok, tag.Message);
        List<GitTag> tags = await _git.GetTagsAsync(_dir);
        GitTag v1 = Assert.Single(tags, t => t.Name == "v1");
        Assert.Equal(olderSha[..7], v1.Sha);

        GitOperationResult branch = await _git.CreateBranchFromAsync(_dir, "from-old", olderSha);
        Assert.True(branch.Ok, branch.Message);
        GitStatus onBranch = await _git.GetStatusAsync(_dir);
        Assert.Equal("from-old", onBranch.Branch);

        GitOperationResult detach = await _git.CheckoutRefAsync(_dir, "v1");
        Assert.True(detach.Ok, detach.Message);
        GitStatus detached = await _git.GetStatusAsync(_dir);
        Assert.True(detached.Detached);

        GitOperationResult addRemote = await _git.AddRemoteAsync(_dir, "origin", "https://example.com/repo.git");
        Assert.True(addRemote.Ok, addRemote.Message);
        List<GitRemote> remotes = await _git.GetRemotesAsync(_dir);
        Assert.Contains(remotes, r => r.Name == "origin" && r.Url == "https://example.com/repo.git");
        GitOperationResult removeRemote = await _git.RemoveRemoteAsync(_dir, "origin");
        Assert.True(removeRemote.Ok, removeRemote.Message);
        Assert.Empty(await _git.GetRemotesAsync(_dir));
    }

    [Fact]
    public async Task GetStatus_ConcurrentCalls_ShareOneQuery()
    {
        await InitRepoAsync();
        for (int i = 0; i < 200; i++)
            Write($"many/f{i}.txt", "x\n");

        Task<GitStatus> first = _git.GetStatusAsync(_dir);
        Task<GitStatus> second = _git.GetStatusAsync(_dir);
        Assert.Same(first, second);

        GitStatus status = await first;
        Assert.True(status.IsRepo);
        Assert.Equal(200, status.Files.Count);
        Assert.All(status.Files, f => Assert.True(f.Untracked));

        // 查询结束后再次调用应发起新一轮查询并返回最新结果
        GitStatus next = await _git.GetStatusAsync(_dir);
        Assert.Equal(200, next.Files.Count);
    }

    [Fact]
    public async Task GetStatus_DoesNotRewriteIndex()
    {
        await InitRepoAsync();
        Write("a.txt", "one\n");
        await _git.CommitAsync(_dir, "init", stageAll: true);
        Write("a.txt", "two\n");

        string indexPath = Path.Combine(_dir, ".git", "index");
        DateTime before = File.GetLastWriteTimeUtc(indexPath);
        await Task.Delay(50);

        GitStatus status = await _git.GetStatusAsync(_dir);
        Assert.Contains(status.Files, f => f.Path == "a.txt" && f.Unstaged);
        Assert.Equal(before, File.GetLastWriteTimeUtc(indexPath));
    }
}
