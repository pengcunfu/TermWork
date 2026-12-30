using System.Text;
using SigxorWorkbench.Core.Git.Models;
using SigxorWorkbench.Core.Git.Services;

namespace SigxorWorkbench.Tests;

/// <summary>用临时仓库验证 hunk 级暂存、取消暂存、放弃与 Amend 的真实 git 行为。</summary>
public class GitHunkIntegrationTests : IDisposable
{
    private readonly string _dir;
    private readonly GitService _git = new();

    public GitHunkIntegrationTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "sigxorworkbench-git-test-" + Guid.NewGuid().ToString("N"));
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
        await RunAsync("config", "core.quotepath", "false");
    }

    private static string Lines(int count) =>
        string.Concat(Enumerable.Range(1, count).Select(i => $"line {i}\n"));

    [Fact]
    public async Task Stage_Unstage_Discard_SingleHunk()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, Lines(20), new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "init");

        // 制造两处相距足够远的修改，形成两个 hunk
        string modified = Lines(20).Replace("line 2\n", "line 2 changed\n").Replace("line 18\n", "line 18 changed\n");
        File.WriteAllText(path, modified, new UTF8Encoding(false));

        GitDiffResult unstaged = await _git.GetDiffAsync(_dir, "a.txt", null, staged: false, untracked: false);
        Assert.Equal(2, unstaged.Hunks.Count);

        GitOperationResult stage = await _git.StageHunkAsync(_dir, "a.txt", 1);
        Assert.True(stage.Ok, stage.Message);

        GitDiffResult afterStage = await _git.GetDiffAsync(_dir, "a.txt", null, staged: false, untracked: false);
        Assert.Single(afterStage.Hunks);
        Assert.Contains(afterStage.Hunks[0].Lines, line => line.Text == "line 2 changed");
        GitDiffResult staged = await _git.GetDiffAsync(_dir, "a.txt", null, staged: true, untracked: false);
        Assert.Single(staged.Hunks);
        Assert.Contains(staged.Hunks[0].Lines, line => line.Text == "line 18 changed");

        GitOperationResult unstage = await _git.UnstageHunkAsync(_dir, "a.txt", 0);
        Assert.True(unstage.Ok, unstage.Message);
        GitDiffResult afterUnstage = await _git.GetDiffAsync(_dir, "a.txt", null, staged: true, untracked: false);
        Assert.Empty(afterUnstage.Hunks);

        GitOperationResult discard = await _git.DiscardHunkAsync(_dir, "a.txt", 1);
        Assert.True(discard.Ok, discard.Message);
        string content = File.ReadAllText(path);
        Assert.Contains("line 2 changed", content);
        Assert.DoesNotContain("line 18 changed", content);
    }

    [Fact]
    public async Task Commit_Amend_ReplacesHeadAndHeadMessageReadsBack()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "b.txt");
        File.WriteAllText(path, "one\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        GitOperationResult first = await _git.CommitAsync(_dir, "首次提交\n\n正文");
        Assert.True(first.Ok, first.Message);
        Assert.Equal("首次提交\n\n正文", await _git.GetHeadMessageAsync(_dir));

        File.WriteAllText(path, "two\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        GitOperationResult amended = await _git.CommitAsync(_dir, "修补后的提交", amend: true);
        Assert.True(amended.Ok, amended.Message);
        Assert.Equal("修补后的提交", await _git.GetHeadMessageAsync(_dir));

        GitCliResult log = await GitCli.RunAsync(_dir, ["rev-list", "--count", "HEAD"]);
        Assert.Equal("1", log.StdOut.Trim());
    }

    [Fact]
    public async Task StageLines_StagesOnlySelectedLine()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "d.txt");
        File.WriteAllText(path, Lines(10), new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "init");

        string modified = Lines(10).Replace("line 3\n", "line 3 changed\n").Replace("line 4\n", "line 4 changed\n");
        File.WriteAllText(path, modified, new UTF8Encoding(false));

        GitOperationResult result = await _git.StageLinesAsync(_dir, "d.txt", 0, 0, 3, 3);
        Assert.True(result.Ok, result.Message);

        GitDiffResult staged = await _git.GetDiffAsync(_dir, "d.txt", null, staged: true, untracked: false);
        Assert.Contains(staged.Hunks[0].Lines, line => line.Text == "line 3 changed");
        Assert.DoesNotContain(staged.Hunks[0].Lines, line => line.Text == "line 4 changed");
        GitDiffResult unstaged = await _git.GetDiffAsync(_dir, "d.txt", null, staged: false, untracked: false);
        Assert.Contains(unstaged.Hunks[0].Lines, line => line.Text == "line 4 changed" && line.Kind == "add");
        Assert.DoesNotContain(unstaged.Hunks[0].Lines, line => line.Text == "line 3 changed" && line.Kind != "context");

        GitOperationResult unstage = await _git.UnstageLinesAsync(_dir, "d.txt", 0, 0, 3, 3);
        Assert.True(unstage.Ok, unstage.Message);
        GitDiffResult stagedAfter = await _git.GetDiffAsync(_dir, "d.txt", null, staged: true, untracked: false);
        Assert.Empty(stagedAfter.Hunks);
        GitDiffResult unstagedAfter = await _git.GetDiffAsync(_dir, "d.txt", null, staged: false, untracked: false);
        Assert.Contains(unstagedAfter.Hunks[0].Lines, line => line.Text == "line 3 changed" && line.Kind == "add");
    }

    [Fact]
    public async Task StageLines_OutOfRangeReportsNoSelection()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "e.txt");
        File.WriteAllText(path, Lines(10), new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "init");
        File.WriteAllText(path, Lines(10).Replace("line 5\n", "line 5 changed\n"), new UTF8Encoding(false));

        GitOperationResult result = await _git.StageLinesAsync(_dir, "e.txt", 0, 0, 80, 90);
        Assert.False(result.Ok);
        Assert.Contains("未选中", result.Message);
    }

    [Fact]
    public async Task Branches_Tags_Stashes_Graph_Operations()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "f.txt");
        File.WriteAllText(path, "base\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "init");

        // 新建并切换分支、重命名、切回主分支后删除
        string main = (await _git.GetStatusAsync(_dir)).Branch;
        Assert.True((await _git.CreateBranchAsync(_dir, "feature/x")).Ok);
        Assert.True((await _git.RenameBranchAsync(_dir, "feature/x", "feature/y")).Ok);
        Assert.True((await _git.CheckoutAsync(_dir, main)).Ok);
        Assert.True((await _git.DeleteBranchAsync(_dir, "feature/y", force: false)).Ok);

        // 标签
        Assert.True((await _git.CreateTagAsync(_dir, "v1.0")).Ok);
        List<GitTag> tags = await _git.GetTagsAsync(_dir);
        Assert.Contains(tags, t => t.Name == "v1.0");
        Assert.True((await _git.DeleteTagAsync(_dir, "v1.0")).Ok);

        // 储藏与恢复
        File.WriteAllText(path, "changed\n", new UTF8Encoding(false));
        GitOperationResult save = await _git.SaveStashAsync(_dir, "测试储藏", includeUntracked: false);
        Assert.True(save.Ok, save.Message);
        List<GitStash> stashes = await _git.GetStashesAsync(_dir);
        Assert.Single(stashes);
        Assert.Contains("测试储藏", stashes[0].Message);
        Assert.Equal("base\n", File.ReadAllText(path));
        GitOperationResult pop = await _git.PopStashAsync(_dir, stashes[0].Ref);
        Assert.True(pop.Ok, pop.Message);
        Assert.Equal("changed\n", File.ReadAllText(path));
        Assert.Empty(await _git.GetStashesAsync(_dir));

        // 图谱包含父提交与装饰引用
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "second");
        List<GitCommit> graph = await _git.GetGraphAsync(_dir, 50);
        Assert.Equal(2, graph.Count);
        Assert.Contains(graph, c => c.Subject == "second" && c.Parents.Count == 1 && c.Refs.Any(r => r.Contains(main)));

        // 详情包含正文与父提交
        GitCommitDetail detail = await _git.GetCommitDetailAsync(_dir, graph[0].Sha);
        Assert.Equal("second", detail.Commit.Subject);
        Assert.Single(detail.Commit.Parents);
    }

    [Fact]
    public async Task Revert_CherryPick_Reset()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "g.txt");
        File.WriteAllText(path, "one\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "c1");
        File.WriteAllText(path, "two\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "c2");
        string c2 = (await GitCli.RunAsync(_dir, ["rev-parse", "HEAD"])).StdOut.Trim();
        string c1 = (await GitCli.RunAsync(_dir, ["rev-parse", "HEAD~1"])).StdOut.Trim();

        GitOperationResult revert = await _git.RevertCommitAsync(_dir, c2);
        Assert.True(revert.Ok, revert.Message);
        Assert.Equal("one\n", File.ReadAllText(path));

        GitOperationResult cherry = await _git.CherryPickAsync(_dir, c2);
        Assert.True(cherry.Ok, cherry.Message);
        Assert.Equal("two\n", File.ReadAllText(path));

        GitOperationResult reset = await _git.ResetAsync(_dir, c1, "hard");
        Assert.True(reset.Ok, reset.Message);
        Assert.Equal("one\n", File.ReadAllText(path));
        GitCliResult count = await GitCli.RunAsync(_dir, ["rev-list", "--count", "HEAD"]);
        Assert.Equal("1", count.StdOut.Trim());
    }

    [Fact]
    public async Task ResolveConflict_Ours_Theirs_Both()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "conflict.txt");
        File.WriteAllText(path, "base\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "base");
        string main = (await GitCli.RunAsync(_dir, ["rev-parse", "--abbrev-ref", "HEAD"])).StdOut.Trim();
        await RunAsync("switch", "-c", "feature");
        File.WriteAllText(path, "feature\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "feature");
        await RunAsync("switch", main);
        File.WriteAllText(path, "main\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "main");

        async Task CreateConflictAsync()
        {
            GitCliResult merge = await GitCli.RunAsync(_dir, ["merge", "--no-edit", "feature"]);
            Assert.False(merge.Success);
        }

        await CreateConflictAsync();
        GitStatus conflicted = await _git.GetStatusAsync(_dir);
        Assert.True(conflicted.Files.Exists(f => f.Path == "conflict.txt" && f.Conflicted));

        GitOperationResult both = await _git.ResolveConflictAsync(_dir, "conflict.txt", "both");
        Assert.True(both.Ok, both.Message);
        string bothText = File.ReadAllText(path);
        Assert.Contains("main", bothText);
        Assert.Contains("feature", bothText);
        Assert.DoesNotContain("<<<<<<<", bothText);
        Assert.False((await _git.GetStatusAsync(_dir)).Files.Exists(f => f.Conflicted));

        await RunAsync("merge", "--abort");
        await CreateConflictAsync();
        GitOperationResult ours = await _git.ResolveConflictAsync(_dir, "conflict.txt", "ours");
        Assert.True(ours.Ok, ours.Message);
        Assert.Equal("main\n", File.ReadAllText(path));

        await RunAsync("merge", "--abort");
        await CreateConflictAsync();
        GitOperationResult theirs = await _git.ResolveConflictAsync(_dir, "conflict.txt", "theirs");
        Assert.True(theirs.Ok, theirs.Message);
        Assert.Equal("feature\n", File.ReadAllText(path));
    }

    [Fact]
    public async Task ConflictFile_ReadsThreeStages_And_SaveResolutionStages()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "merge.txt");
        File.WriteAllText(path, "base\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "base");
        string main = (await GitCli.RunAsync(_dir, ["rev-parse", "--abbrev-ref", "HEAD"])).StdOut.Trim();
        await RunAsync("switch", "-c", "feature");
        File.WriteAllText(path, "feature\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "feature");
        await RunAsync("switch", main);
        File.WriteAllText(path, "main\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "main");
        GitCliResult merge = await GitCli.RunAsync(_dir, ["merge", "--no-edit", "feature"]);
        Assert.False(merge.Success);

        GitConflictFile conflict = await _git.GetConflictFileAsync(_dir, "merge.txt");
        Assert.True(conflict.HasBase);
        Assert.True(conflict.HasOurs);
        Assert.True(conflict.HasTheirs);
        Assert.Equal("base\n", conflict.Base);
        Assert.Equal("main\n", conflict.Ours);
        Assert.Equal("feature\n", conflict.Theirs);
        Assert.Contains("<<<<<<<", conflict.Working);
        Assert.False(conflict.IsBinary);

        GitOperationResult save = await _git.SaveConflictResolutionAsync(_dir, "merge.txt", "resolved\n");
        Assert.True(save.Ok, save.Message);
        Assert.Equal("resolved\n", File.ReadAllText(path));
        Assert.False((await _git.GetStatusAsync(_dir)).Files.Exists(f => f.Conflicted));
    }

    [Fact]
    public async Task BlameLine_ReturnsAuthorAndSummary()
    {
        await InitRepoAsync();
        File.WriteAllText(Path.Combine(_dir, "blame.txt"), "first\nsecond\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "初始提交");

        GitBlameLine blame = await _git.GetBlameLineAsync(_dir, "blame.txt", 2);
        Assert.False(string.IsNullOrEmpty(blame.Sha));
        Assert.Equal("测试用户", blame.Author);
        Assert.Equal("初始提交", blame.Summary);
        Assert.False(string.IsNullOrEmpty(blame.Date));

        GitBlameLine missing = await _git.GetBlameLineAsync(_dir, "missing.txt", 1);
        Assert.Equal("", missing.Sha);
    }

    [Fact]
    public async Task UnstageHunk_OnNewFile_RemovesFromIndex()
    {
        await InitRepoAsync();
        File.WriteAllText(Path.Combine(_dir, "base.txt"), "base\n", new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "init");

        string path = Path.Combine(_dir, "new.txt");
        File.WriteAllText(path, Lines(5), new UTF8Encoding(false));
        await RunAsync("add", "-A");

        GitDiffResult staged = await _git.GetDiffAsync(_dir, "new.txt", null, staged: true, untracked: false);
        Assert.Single(staged.Hunks);

        GitOperationResult result = await _git.UnstageHunkAsync(_dir, "new.txt", 0);
        Assert.True(result.Ok, result.Message);
        GitStatus status = await _git.GetStatusAsync(_dir);
        GitFileChange? change = status.Files.Find(f => f.Path == "new.txt");
        Assert.NotNull(change);
        Assert.True(change!.Untracked);
        Assert.False(change.Staged);
    }

    [Fact]
    public async Task StageHunk_OutOfRangeReportsRefresh()
    {
        await InitRepoAsync();
        string path = Path.Combine(_dir, "c.txt");
        File.WriteAllText(path, Lines(10), new UTF8Encoding(false));
        await RunAsync("add", "-A");
        await RunAsync("commit", "-q", "-m", "init");
        File.WriteAllText(path, Lines(10).Replace("line 3\n", "line 3 changed\n"), new UTF8Encoding(false));

        GitOperationResult result = await _git.StageHunkAsync(_dir, "c.txt", 9);
        Assert.False(result.Ok);
        Assert.Contains("刷新", result.Message);
    }
}
