using SigxorWorkbench.Core.Claude.Models;
using SigxorWorkbench.Core.Claude.Services;

namespace SigxorWorkbench.Tests;

public class ClaudeSkillTests
{
    private static string CreateUserSkill(string configDir, string dirName, string content, params string[] extraFiles)
    {
        string skillDir = Path.Combine(configDir, "skills", dirName);
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), content);
        foreach (string rel in extraFiles)
        {
            string full = Path.Combine(skillDir, rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "# " + rel + "\n");
        }
        return skillDir;
    }

    [Fact]
    public void List_ScansUserAndProjectSkills_WithFrontmatterAndFiles()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        string workspace = Path.Combine(tmp.Path, "workspace");

        CreateUserSkill(configDir, "git-commit", """
            ---
            name: git-commit
            version: 1.2.0
            description: |
              自动用中文提交 git 变更。
              不附加任何 AI 署名。
            ---

            # Git 自动提交
            """, "references/rules.md", "scripts/check.ps1");

        string projectSkillDir = Path.Combine(workspace, ".claude", "skills", "local-helper");
        Directory.CreateDirectory(projectSkillDir);
        File.WriteAllText(Path.Combine(projectSkillDir, "SKILL.md"), """
            ---
            name: local-helper
            description: "项目内辅助技能"
            ---

            正文说明
            """);

        // 没有 SKILL.md 的目录不视为技能
        Directory.CreateDirectory(Path.Combine(configDir, "skills", "not-a-skill"));
        File.WriteAllText(Path.Combine(configDir, "skills", "not-a-skill", "README.md"), "x");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);
        List<ClaudeSkillInfo> skills = service.List(workspace);

        Assert.Equal(2, skills.Count);
        ClaudeSkillInfo user = skills[0];
        Assert.Equal("user:git-commit", user.Id);
        Assert.Equal("user", user.Source);
        Assert.Equal("git-commit", user.Name);
        Assert.Contains("自动用中文提交 git 变更", user.Description);
        Assert.Contains("不附加任何 AI 署名", user.Description);
        Assert.Equal(["SKILL.md", "references/rules.md", "scripts/check.ps1"], user.Files.Select(f => f.Path).ToArray());
        Assert.True(user.Files[0].IsMarkdown);

        ClaudeSkillInfo project = skills[1];
        Assert.Equal("project:local-helper", project.Id);
        Assert.Equal("project", project.Source);
        Assert.Equal("项目内辅助技能", project.Description);

        // 未传工作空间时不包含项目级技能
        Assert.Single(service.List());
    }

    [Fact]
    public void Read_ReturnsSkillContent_AndRejectsPathTraversal()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        CreateUserSkill(configDir, "demo", "---\nname: demo\n---\n\n# Demo\nbody\n", "references/a.md");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);

        ClaudeSkillContent defaultFile = service.Read(null, "user", "demo");
        Assert.Equal("SKILL.md", defaultFile.Path);
        Assert.True(defaultFile.IsMarkdown);
        Assert.Contains("# Demo", defaultFile.Content);
        Assert.False(defaultFile.IsBinary);

        ClaudeSkillContent nested = service.Read(null, "user", "demo", "references/a.md");
        Assert.Equal("references/a.md", nested.Path);
        Assert.Contains("references/a.md", nested.Content);

        Assert.Throws<InvalidOperationException>(() => service.Read(null, "user", "demo", "../demo2/SKILL.md"));
        Assert.Throws<InvalidOperationException>(() => service.Read(null, "user", ".."));
        Assert.Throws<InvalidOperationException>(() => service.Read(null, "other", "demo"));
        Assert.Throws<DirectoryNotFoundException>(() => service.Read(null, "user", "missing"));
    }

    [Fact]
    public void Read_MediaFiles_ReturnsImageKindAndResolvesForMediaRoute()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        string skillDir = CreateUserSkill(configDir, "demo", "---\nname: demo\n---\n", "assets/icon.ico", "assets/logo.svg");
        byte[] icoBytes = new byte[22];
        icoBytes[2] = 1;
        icoBytes[4] = 1;
        icoBytes[6] = 16;
        icoBytes[7] = 16;
        File.WriteAllBytes(Path.Combine(skillDir, "assets", "icon.ico"), icoBytes);
        File.WriteAllText(
            Path.Combine(skillDir, "assets", "logo.svg"),
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"16\" height=\"16\"></svg>");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);

        ClaudeSkillContent icoContent = service.Read(null, "user", "demo", "assets/icon.ico");
        Assert.Equal("image", icoContent.Kind);
        Assert.True(icoContent.IsBinary);
        Assert.Equal("", icoContent.Content);

        ClaudeSkillContent svg = service.Read(null, "user", "demo", "assets/logo.svg");
        Assert.Equal("image", svg.Kind);
        Assert.True(svg.IsBinary);
        Assert.Equal("", svg.Content);

        Assert.Equal(
            Path.Combine(skillDir, "assets", "icon.ico"),
            service.ResolveMediaFile(null, "user", "demo", "assets/icon.ico"));
        Assert.Null(service.ResolveMediaFile(null, "user", "demo", "../other/icon.ico"));
        Assert.Null(service.ResolveMediaFile(null, "user", "demo", ""));
        Assert.Null(service.ResolveMediaFile(null, "user", "demo", "assets/missing.ico"));
        Assert.Null(service.ResolveMediaFile(null, "other", "demo", "assets/icon.ico"));
    }

    [Fact]
    public void SyncNow_MirrorsFilesAndDeletions()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        string skillDir = CreateUserSkill(configDir, "alpha", "---\nname: alpha\n---\nhello\n", "references/a.md");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);
        Assert.True(File.Exists(Path.Combine(backupDir, "alpha", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(backupDir, "alpha", "references", "a.md")));

        // 修改文件、删除文件、新增文件
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: alpha\n---\nupdated content\n");
        File.Delete(Path.Combine(skillDir, "references", "a.md"));
        File.WriteAllText(Path.Combine(skillDir, "new.txt"), "new");
        File.WriteAllText(Path.Combine(backupDir, "alpha", "stale.txt"), "stale");

        ClaudeSkillSyncResult result = service.SyncNow();
        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.Copied);
        Assert.Equal(2, result.Deleted);
        Assert.Equal(2, result.FileCount);
        Assert.Contains("updated content", File.ReadAllText(Path.Combine(backupDir, "alpha", "SKILL.md")));
        Assert.True(File.Exists(Path.Combine(backupDir, "alpha", "new.txt")));
        Assert.False(File.Exists(Path.Combine(backupDir, "alpha", "references", "a.md")));
        Assert.False(File.Exists(Path.Combine(backupDir, "alpha", "stale.txt")));

        ClaudeSkillSyncStatus status = service.GetSyncStatus();
        Assert.True(status.SourceExists);
        Assert.True(status.BackupExists);
        Assert.Equal(2, status.FileCount);
        Assert.NotNull(status.SyncedAt);
        Assert.Null(status.LastError);
    }

    [Fact]
    public void SyncNow_PreservesBackupWhenSourceDirectoryMissing()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        Directory.CreateDirectory(Path.Combine(backupDir, "alpha"));
        File.WriteAllText(Path.Combine(backupDir, "alpha", "SKILL.md"), "backup");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);
        ClaudeSkillSyncResult result = service.SyncNow();

        Assert.False(result.Ok);
        Assert.False(service.GetSyncStatus().SourceExists);
        Assert.True(File.Exists(Path.Combine(backupDir, "alpha", "SKILL.md")));
    }

    [Fact]
    public void RestoreFromBackup_OverwritesSourceDirectory()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        string skillDir = CreateUserSkill(configDir, "alpha", "old");
        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);

        // 改动备份后恢复
        File.WriteAllText(Path.Combine(backupDir, "alpha", "SKILL.md"), "restored");
        File.WriteAllText(Path.Combine(skillDir, "extra.txt"), "extra");

        ClaudeSkillSyncResult result = service.RestoreFromBackup();

        Assert.True(result.Ok, result.Error);
        Assert.Equal("restored", File.ReadAllText(Path.Combine(skillDir, "SKILL.md")));
        Assert.False(File.Exists(Path.Combine(skillDir, "extra.txt")));
    }

    [Fact]
    public void Write_SavesSkillFileAndDetectsConflict()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        CreateUserSkill(configDir, "demo", "---\nname: demo\n---\nold content\n");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: false);
        ClaudeSkillContent before = service.Read(null, "user", "demo");
        Assert.Equal("markdown", before.Kind);
        Assert.Equal("markdown", before.Language);
        Assert.NotNull(before.Encoding);
        Assert.NotNull(before.Eol);

        var saved = service.Write(null, "user", "demo", "SKILL.md", "---\nname: demo\n---\nnew content\n", "utf-8", "lf", before.MtimeMs);
        Assert.True(saved.Ok, saved.Message);
        Assert.Contains("new content", File.ReadAllText(Path.Combine(configDir, "skills", "demo", "SKILL.md")));

        // 用旧 mtime 再写入应触发冲突
        var conflict = service.Write(null, "user", "demo", "SKILL.md", "stale", "utf-8", "lf", before.MtimeMs);
        Assert.False(conflict.Ok);
        Assert.True(conflict.Conflict);

        Assert.Throws<InvalidOperationException>(() =>
            service.Write(null, "user", "demo", "../escape.txt", "x", "utf-8", "lf", null));
    }

    [Fact]
    public async Task Watcher_SyncsNewSkillInRealTime()
    {
        using var tmp = new TempDir();
        string configDir = Path.Combine(tmp.Path, "claude-config");
        string backupDir = Path.Combine(tmp.Path, "backup");
        CreateUserSkill(configDir, "initial", "initial");

        using var service = new ClaudeSkillService(configDir, backupDir, enableWatcher: true);
        Assert.True(service.GetSyncStatus().Watching);

        string newSkillDir = Path.Combine(configDir, "skills", "fresh");
        Directory.CreateDirectory(newSkillDir);
        File.WriteAllText(Path.Combine(newSkillDir, "SKILL.md"), "fresh content");

        string expected = Path.Combine(backupDir, "fresh", "SKILL.md");
        DateTime deadline = DateTime.UtcNow.AddSeconds(6);
        while (!File.Exists(expected) && DateTime.UtcNow < deadline)
            await Task.Delay(100);

        Assert.True(File.Exists(expected));
        Assert.Equal("fresh content", File.ReadAllText(expected));

        // 删除后同步移除备份中的对应文件
        Directory.Delete(newSkillDir, recursive: true);
        deadline = DateTime.UtcNow.AddSeconds(6);
        while (File.Exists(expected) && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        Assert.False(File.Exists(expected));
    }
}
