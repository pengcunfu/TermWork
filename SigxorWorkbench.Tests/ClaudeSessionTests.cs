using SigxorWorkbench.Core.Claude.Models;
using SigxorWorkbench.Core.Claude.Services;

namespace SigxorWorkbench.Tests;

public class ClaudeSessionTests
{
    [Fact]
    public void EncodeProjectPath_ReplacesNonAlphanumericWithDash()
    {
        Assert.Equal(
            "D--Home--------SigxorWorkbench",
            ClaudeSessionService.EncodeProjectPath(@"D:\Home\燧岚开发盒子\SigxorWorkbench"));
        Assert.Equal(
            "d--Fireneb--------xhs-agent",
            ClaudeSessionService.EncodeProjectPath(@"d:\Fireneb\媒体\小红书\xhs_agent"));
    }

    [Fact]
    public void List_ReadsVsCodeSessionMetadataAndSortsByUpdatedAt()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string projectsRoot = Path.Combine(tmp.Path, "projects");
        string projectDir = Path.Combine(projectsRoot, ClaudeSessionService.EncodeProjectPath(workspace));
        Directory.CreateDirectory(projectDir);

        string older = Path.Combine(projectDir, "11111111-1111-1111-1111-111111111111.jsonl");
        File.WriteAllLines(older,
        [
            """{"type":"user","message":{"role":"user","content":"帮我优化小红书排版"},"sessionId":"11111111-1111-1111-1111-111111111111","entrypoint":"claude-vscode","gitBranch":"main","cwd":"C:\\work","isSidechain":false}""",
            """{"type":"ai-title","aiTitle":"小红书排版优化","sessionId":"11111111-1111-1111-1111-111111111111"}""",
        ]);
        File.SetLastWriteTimeUtc(older, new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));

        string newer = Path.Combine(projectDir, "22222222-2222-2222-2222-222222222222.jsonl");
        File.WriteAllLines(newer,
        [
            """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"<command-message>git-commit</command-message><command-name>/git-commit</command-name><command-args>提交代码</command-args>"}]},"sessionId":"22222222-2222-2222-2222-222222222222","entrypoint":"cli","gitBranch":"master","isSidechain":false}""",
        ]);
        File.SetLastWriteTimeUtc(newer, new DateTime(2026, 12, 2, 9, 30, 0, DateTimeKind.Utc));

        var service = new ClaudeSessionService(projectsRoot);
        List<ClaudeSessionInfo> sessions = service.List(workspace);

        Assert.Equal(2, sessions.Count);
        Assert.Equal("22222222-2222-2222-2222-222222222222", sessions[0].SessionId);
        Assert.Equal("cli", sessions[0].Entrypoint);
        Assert.Equal("/git-commit 提交代码", sessions[0].Title);
        Assert.Equal("master", sessions[0].Branch);

        Assert.Equal("11111111-1111-1111-1111-111111111111", sessions[1].SessionId);
        Assert.Equal("claude-vscode", sessions[1].Entrypoint);
        Assert.Equal("小红书排版优化", sessions[1].Title);
        Assert.Equal("帮我优化小红书排版", sessions[1].Prompt);
        Assert.Equal("main", sessions[1].Branch);
        Assert.Equal("2026-12-01T08:00:00.0000000Z", sessions[1].UpdatedAt);
    }

    [Fact]
    public void List_ReadsAiTitleFromLargeFileTail()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string projectsRoot = Path.Combine(tmp.Path, "projects");
        string projectDir = Path.Combine(projectsRoot, ClaudeSessionService.EncodeProjectPath(workspace));
        Directory.CreateDirectory(projectDir);
        string file = Path.Combine(projectDir, "33333333-3333-3333-3333-333333333333.jsonl");

        var lines = new List<string>
        {
            """{"type":"user","message":{"role":"user","content":"实现一个大功能"},"sessionId":"33333333-3333-3333-3333-333333333333","entrypoint":"claude-vscode","gitBranch":"dev","isSidechain":false}""",
        };
        string filler = new('x', 4096);
        for (int i = 0; i < 300; i++)
            lines.Add($$"""{"type":"ephemeral","payload":"{{filler}}"}""");
        lines.Add("""{"type":"ai-title","aiTitle":"大功能实现","sessionId":"33333333-3333-3333-3333-333333333333"}""");
        File.WriteAllLines(file, lines);
        Assert.True(new FileInfo(file).Length > 1024 * 1024);

        var service = new ClaudeSessionService(projectsRoot);
        ClaudeSessionInfo session = Assert.Single(service.List(workspace));
        Assert.Equal("大功能实现", session.Title);
        Assert.Equal("实现一个大功能", session.Prompt);
        Assert.Equal("claude-vscode", session.Entrypoint);
        Assert.Equal("dev", session.Branch);
    }

    [Fact]
    public void List_RefreshesCacheWhenFileChanges()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string projectsRoot = Path.Combine(tmp.Path, "projects");
        string projectDir = Path.Combine(projectsRoot, ClaudeSessionService.EncodeProjectPath(workspace));
        Directory.CreateDirectory(projectDir);
        string file = Path.Combine(projectDir, "44444444-4444-4444-4444-444444444444.jsonl");
        File.WriteAllLines(file,
        [
            """{"type":"user","message":{"role":"user","content":"第一条消息"},"sessionId":"44444444-4444-4444-4444-444444444444","entrypoint":"claude-vscode"}""",
        ]);

        var service = new ClaudeSessionService(projectsRoot);
        Assert.Equal("第一条消息", Assert.Single(service.List(workspace)).Title);

        File.AppendAllText(file, """{"type":"ai-title","aiTitle":"更新后的标题","sessionId":"44444444-4444-4444-4444-444444444444"}""" + "\n");
        Assert.Equal("更新后的标题", Assert.Single(service.List(workspace)).Title);
    }

    [Fact]
    public void Delete_RemovesTranscriptAndSessionDirectory()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string projectsRoot = Path.Combine(tmp.Path, "projects");
        string projectDir = Path.Combine(projectsRoot, ClaudeSessionService.EncodeProjectPath(workspace));
        Directory.CreateDirectory(projectDir);
        const string id = "55555555-5555-5555-5555-555555555555";
        string file = Path.Combine(projectDir, id + ".jsonl");
        File.WriteAllText(file, "{}");
        string subDir = Path.Combine(projectDir, id, "tool-results");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "result.txt"), "data");

        var service = new ClaudeSessionService(projectsRoot);
        Assert.True(service.Delete(workspace, id));
        Assert.False(File.Exists(file));
        Assert.False(Directory.Exists(Path.Combine(projectDir, id)));
        Assert.False(service.Delete(workspace, id));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("a/b")]
    [InlineData("")]
    public void Delete_RejectsInvalidSessionId(string id)
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        var service = new ClaudeSessionService(Path.Combine(tmp.Path, "projects"));
        Assert.Throws<InvalidOperationException>(() => service.Delete(workspace, id));
    }
}
