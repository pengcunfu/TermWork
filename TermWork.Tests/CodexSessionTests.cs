using System.Text.Json;
using TermWork.Core.Codex.Models;
using TermWork.Core.Codex.Services;

namespace TermWork.Tests;

public class CodexSessionTests
{
    private static string WriteSession(
        string codexHome,
        string datePath,
        string sessionId,
        string cwd,
        string prompt,
        string originator = "codex-tui",
        string source = "cli",
        DateTime? mtime = null)
    {
        string directory = Path.Combine(codexHome, "sessions", datePath);
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, $"rollout-2026-12-17T16-54-54-{sessionId}.jsonl");
        string meta = JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-17T08:55:08.387Z",
            type = "session_meta",
            payload = new
            {
                session_id = sessionId,
                id = sessionId,
                cwd,
                originator,
                source,
                cli_version = "0.146.1",
            },
        });
        string userMessage = JsonSerializer.Serialize(new
        {
            timestamp = "2026-12-17T08:55:08.458Z",
            type = "event_msg",
            payload = new { type = "user_message", message = prompt },
        });
        File.WriteAllLines(file, [meta, userMessage, """{"type":"event_msg","payload":{"type":"task_complete"}}"""]);
        if (mtime is not null)
            File.SetLastWriteTimeUtc(file, mtime.Value);
        return file;
    }

    [Fact]
    public void List_FiltersByWorkspaceReadsIndexTitleAndSorts()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string otherWorkspace = Path.Combine(tmp.Path, "other");
        Directory.CreateDirectory(otherWorkspace);
        string codexHome = Path.Combine(tmp.Path, "codex");

        const string olderId = "01a28336-2a72-7a20-94dc-d01299def02a";
        const string newerId = "01a28336-1111-7220-94dc-d01299def02b";
        const string otherId = "01a28336-2222-7220-94dc-d01299def02c";
        WriteSession(codexHome, Path.Combine("2026", "12", "17"), olderId, workspace, "帮我看下项目结构",
            mtime: new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc));
        WriteSession(codexHome, Path.Combine("2026", "12", "18"), newerId, workspace, "第一行\n第二行  内容",
            originator: "Codex Desktop", source: "vscode",
            mtime: new DateTime(2026, 12, 2, 9, 30, 0, DateTimeKind.Utc));
        string otherFile = WriteSession(codexHome, Path.Combine("2026", "12", "19"), otherId, otherWorkspace, "别的项目",
            mtime: new DateTime(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc));
        File.WriteAllLines(Path.Combine(codexHome, "session_index.jsonl"),
        [
            $$"""{"id":"{{newerId}}","thread_name":"会话标题","updated_at":"2026-12-02T09:30:00Z"}""",
        ]);

        var service = new CodexSessionService(codexHome);
        List<CodexSessionInfo> sessions = service.List(workspace);

        Assert.Equal(2, sessions.Count);
        Assert.Equal(newerId, sessions[0].SessionId);
        Assert.Equal("会话标题", sessions[0].Title);
        Assert.Equal("第一行 第二行 内容", sessions[0].Prompt);
        Assert.Equal("Codex Desktop", sessions[0].Originator);
        Assert.Equal("vscode", sessions[0].Source);
        Assert.Equal("2026-12-02T09:30:00.0000000Z", sessions[0].UpdatedAt);

        Assert.Equal(olderId, sessions[1].SessionId);
        Assert.Equal("帮我看下项目结构", sessions[1].Title);
        Assert.Equal("codex-tui", sessions[1].Originator);
        Assert.Equal("cli", sessions[1].Source);
        Assert.True(File.Exists(otherFile));
    }

    [Fact]
    public void List_RefreshesCacheWhenFileChanges()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string codexHome = Path.Combine(tmp.Path, "codex");
        const string id = "01a28336-3333-7220-94dc-d01299def02d";
        string file = WriteSession(codexHome, Path.Combine("2026", "12", "17"), id, workspace, "第一条消息");

        var service = new CodexSessionService(codexHome);
        Assert.Equal("第一条消息", Assert.Single(service.List(workspace)).Title);

        File.AppendAllText(file, """{"type":"event_msg","payload":{"type":"token_count"}}""" + "\n");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));
        Assert.Single(service.List(workspace));
    }

    [Fact]
    public void Delete_RemovesRolloutAndIndexEntry()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        Directory.CreateDirectory(workspace);
        string codexHome = Path.Combine(tmp.Path, "codex");
        const string id = "01a28336-4444-7220-94dc-d01299def02e";
        const string otherId = "01a28336-5555-7220-94dc-d01299def02f";
        string file = WriteSession(codexHome, Path.Combine("2026", "12", "17"), id, workspace, "要删除的会话");
        string otherFile = WriteSession(codexHome, Path.Combine("2026", "12", "17"), otherId, workspace, "保留的会话");
        string indexFile = Path.Combine(codexHome, "session_index.jsonl");
        File.WriteAllLines(indexFile,
        [
            $$"""{"id":"{{id}}","thread_name":"待删除","updated_at":"2026-12-02T09:30:00Z"}""",
            $$"""{"id":"{{otherId}}","thread_name":"保留","updated_at":"2026-12-02T09:31:00Z"}""",
        ]);

        var service = new CodexSessionService(codexHome);
        Assert.True(service.Delete(workspace, id));
        Assert.False(File.Exists(file));
        Assert.True(File.Exists(otherFile));
        Assert.DoesNotContain(id, File.ReadAllText(indexFile));
        Assert.Contains(otherId, File.ReadAllText(indexFile));
        Assert.False(service.Delete(workspace, id));
    }

    [Fact]
    public void Delete_RejectsSessionsFromOtherWorkspace()
    {
        using var tmp = new TempDir();
        string workspace = Path.Combine(tmp.Path, "workspace");
        string otherWorkspace = Path.Combine(tmp.Path, "other");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(otherWorkspace);
        string codexHome = Path.Combine(tmp.Path, "codex");
        const string id = "01a28336-6666-7220-94dc-d01299def030";
        string file = WriteSession(codexHome, Path.Combine("2026", "12", "17"), id, otherWorkspace, "别的项目");

        var service = new CodexSessionService(codexHome);
        Assert.False(service.Delete(workspace, id));
        Assert.True(File.Exists(file));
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
        var service = new CodexSessionService(Path.Combine(tmp.Path, "codex"));
        Assert.Throws<InvalidOperationException>(() => service.Delete(workspace, id));
    }
}
