using System.Text;
using SigxorWorkbench.Core.Files.Models;
using SigxorWorkbench.Core.Files.Services;
using SigxorWorkbench.Core.Workspaces.Models;
using SigxorWorkbench.Core.Workspaces.Services;

namespace SigxorWorkbench.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sigxorworkbench-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { }
    }
}

public class WorkspaceIconScannerTests
{
    private static byte[] Png(int width, int height)
    {
        byte[] bytes = new byte[24];
        byte[] signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        signature.CopyTo(bytes, 0);
        bytes[12] = (byte)'I';
        bytes[13] = (byte)'H';
        bytes[14] = (byte)'D';
        bytes[15] = (byte)'R';
        bytes[16] = (byte)(width >> 24);
        bytes[17] = (byte)(width >> 16);
        bytes[18] = (byte)(width >> 8);
        bytes[19] = (byte)width;
        bytes[20] = (byte)(height >> 24);
        bytes[21] = (byte)(height >> 16);
        bytes[22] = (byte)(height >> 8);
        bytes[23] = (byte)height;
        return bytes;
    }

    private static byte[] Ico(int width, int height)
    {
        byte[] bytes = new byte[22];
        bytes[2] = 1;
        bytes[4] = 1;
        bytes[6] = (byte)width;
        bytes[7] = (byte)height;
        return bytes;
    }

    private static byte[] Svg(string attributes) =>
        Encoding.UTF8.GetBytes($"<svg xmlns=\"http://www.w3.org/2000/svg\" {attributes}></svg>");

    private static byte[] Jpeg(int width, int height) =>
    [
        0xFF, 0xD8,
        0xFF, 0xC0, 0x00, 0x11, 0x08,
        (byte)(height >> 8), (byte)height,
        (byte)(width >> 8), (byte)width,
        0x03, 0x01, 0x11, 0x00, 0x02, 0x11, 0x01, 0x03, 0x11, 0x01,
        0xFF, 0xD9,
    ];

    [Fact]
    public void Scan_FindsImagesAndSkipsDependencyDirs()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(Path.Combine(tmp.Path, "assets", "icons"));
        Directory.CreateDirectory(Path.Combine(tmp.Path, "node_modules", "pkg"));
        Directory.CreateDirectory(Path.Combine(tmp.Path, ".git"));
        Directory.CreateDirectory(Path.Combine(tmp.Path, "dist"));
        File.WriteAllBytes(Path.Combine(tmp.Path, "logo.png"), Png(32, 32));
        File.WriteAllBytes(Path.Combine(tmp.Path, "assets", "icons", "app.svg"), Svg("width=\"24\" height=\"24\""));
        File.WriteAllBytes(Path.Combine(tmp.Path, "favicon.ico"), Ico(16, 16));
        File.WriteAllBytes(Path.Combine(tmp.Path, "node_modules", "pkg", "x.png"), Png(32, 32));
        File.WriteAllBytes(Path.Combine(tmp.Path, ".git", "y.png"), Png(32, 32));
        File.WriteAllBytes(Path.Combine(tmp.Path, "dist", "z.png"), Png(32, 32));
        File.WriteAllText(Path.Combine(tmp.Path, "readme.md"), "x");

        WorkspaceIconScanResult result = WorkspaceIconScanner.Scan(tmp.Path);

        Assert.False(result.Truncated);
        Assert.Equal(
            ["favicon.ico", "logo.png", "assets/icons/app.svg"],
            result.Icons.Select(i => i.Path).ToArray());
    }

    [Fact]
    public void Scan_RejectsNonSquareImages()
    {
        using var tmp = new TempDir();
        File.WriteAllBytes(Path.Combine(tmp.Path, "wide.png"), Png(64, 32));
        File.WriteAllBytes(Path.Combine(tmp.Path, "tall.ico"), Ico(16, 32));
        File.WriteAllBytes(Path.Combine(tmp.Path, "wide.svg"), Svg("width=\"120\" height=\"60\""));
        File.WriteAllBytes(Path.Combine(tmp.Path, "viewbox.svg"), Svg("viewBox=\"0 0 48 32\""));
        File.WriteAllBytes(Path.Combine(tmp.Path, "viewbox-square.svg"), Svg("viewBox=\"0 0 48 48\""));
        File.WriteAllBytes(Path.Combine(tmp.Path, "square.png"), Png(64, 64));
        File.WriteAllBytes(Path.Combine(tmp.Path, "square.jpg"), Jpeg(48, 48));
        File.WriteAllBytes(Path.Combine(tmp.Path, "wide.jpg"), Jpeg(48, 24));

        WorkspaceIconScanResult result = WorkspaceIconScanner.Scan(tmp.Path);

        Assert.Equal(
            ["square.jpg", "square.png", "viewbox-square.svg"],
            result.Icons.Select(i => i.Path).ToArray());
    }

    [Fact]
    public void Scan_RespectsMaxResults()
    {
        using var tmp = new TempDir();
        for (int i = 0; i < 5; i++)
            File.WriteAllBytes(Path.Combine(tmp.Path, $"icon{i}.png"), Png(16, 16));

        WorkspaceIconScanResult result = WorkspaceIconScanner.Scan(tmp.Path, maxResults: 3);

        Assert.True(result.Truncated);
        Assert.Equal(3, result.Icons.Count);
    }
}

public class WorkspaceFileServiceTests
{
    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/../../secret.txt")]
    [InlineData("..\\secret.txt")]
    public void ResolvePath_RejectsTraversal(string rel)
    {
        using var tmp = new TempDir();
        Assert.Throws<InvalidOperationException>(() => WorkspaceFileService.ResolvePath(tmp.Path, rel));
    }

    [Fact]
    public void ResolvePath_AllowsNestedPath()
    {
        using var tmp = new TempDir();
        string full = WorkspaceFileService.ResolvePath(tmp.Path, "src/a/b.cs");
        Assert.StartsWith(Path.GetFullPath(tmp.Path), full, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(Path.Combine("src", "a", "b.cs"), full);
    }

    [Fact]
    public void List_SortsDirsFirstAndShowsAllDirs()
    {
        using var tmp = new TempDir();
        Directory.CreateDirectory(Path.Combine(tmp.Path, "src"));
        Directory.CreateDirectory(Path.Combine(tmp.Path, "node_modules"));
        Directory.CreateDirectory(Path.Combine(tmp.Path, ".git"));
        File.WriteAllText(Path.Combine(tmp.Path, "b.txt"), "b");
        File.WriteAllText(Path.Combine(tmp.Path, "A.cs"), "a");

        var service = new WorkspaceFileService();
        DirectoryListing listing = service.List(tmp.Path, "");
        Assert.Equal([".git", "node_modules", "src", "A.cs", "b.txt"], listing.Entries.Select(e => e.Name).ToArray());
        Assert.True(listing.Entries[0].IsDir);
    }

    [Fact]
    public void ReadWrite_RoundTripsEncodingAndEol()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        string file = Path.Combine(tmp.Path, "中文.txt");
        File.WriteAllBytes(file, EncodingService.Encode("第一行\r\n第二行\r\n", "utf-8-bom"));

        FileReadResult read = service.Read(tmp.Path, "中文.txt");
        Assert.Equal("utf-8-bom", read.Encoding);
        Assert.Equal("crlf", read.Eol);
        Assert.Equal("第一行\r\n第二行\r\n", read.Content);
        Assert.False(read.IsBinary);

        FileWriteResult write = service.Write(tmp.Path, "中文.txt", "改后\n第二行\n", "utf-8-bom", "crlf", read.MtimeMs);
        Assert.True(write.Ok);
        byte[] bytes = File.ReadAllBytes(file);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        Assert.Equal("改后\r\n第二行\r\n", Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3));
    }

    [Fact]
    public void Write_DetectsExternalConflict()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        string file = Path.Combine(tmp.Path, "a.txt");
        File.WriteAllText(file, "one");
        FileReadResult read = service.Read(tmp.Path, "a.txt");
        File.WriteAllText(file, "changed externally");

        FileWriteResult write = service.Write(tmp.Path, "a.txt", "mine", read.Encoding!, read.Eol!, read.MtimeMs - 5000);
        Assert.False(write.Ok);
        Assert.True(write.Conflict);
    }

    [Fact]
    public void Read_RecognizesIcoAndSvgAsImages()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        byte[] ico = new byte[22];
        ico[2] = 1;
        ico[4] = 1;
        ico[6] = 16;
        ico[7] = 16;
        File.WriteAllBytes(Path.Combine(tmp.Path, "app.ico"), ico);
        File.WriteAllText(
            Path.Combine(tmp.Path, "logo.svg"),
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"16\" height=\"16\"></svg>");

        FileReadResult icoRead = service.Read(tmp.Path, "app.ico");
        Assert.Equal("image", icoRead.Kind);
        Assert.True(icoRead.IsBinary);
        Assert.Null(icoRead.Content);
        Assert.Equal("image/x-icon", FileTypeDetector.GetContentType("app.ico"));

        FileReadResult svgRead = service.Read(tmp.Path, "logo.svg");
        Assert.Equal("image", svgRead.Kind);
        Assert.True(svgRead.IsBinary);
        Assert.Null(svgRead.Content);
        Assert.Equal("image/svg+xml", FileTypeDetector.GetContentType("logo.svg"));
    }

    [Fact]
    public void Read_BinaryDetected()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        File.WriteAllBytes(Path.Combine(tmp.Path, "data.bin"), [0x00, 0x01, 0x02, 0x00, 0xFF]);
        FileReadResult read = service.Read(tmp.Path, "data.bin");
        Assert.True(read.IsBinary);
        Assert.Equal("binary", read.Kind);
    }

    [Fact]
    public void Read_Gb18030Decoded()
    {
        using var tmp = new TempDir();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var service = new WorkspaceFileService();
        byte[] gbk = Encoding.GetEncoding("GB18030").GetBytes("中文内容");
        File.WriteAllBytes(Path.Combine(tmp.Path, "gbk.txt"), gbk);
        FileReadResult read = service.Read(tmp.Path, "gbk.txt");
        Assert.Equal("gb18030", read.Encoding);
        Assert.Equal("中文内容", read.Content);
    }

    [Fact]
    public void CreateFileAndDir_CreatesAndRejectsDuplicates()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();

        string file = service.CreateFile(tmp.Path, "src/new.txt");
        Assert.Equal("src/new.txt", file);
        Assert.True(File.Exists(Path.Combine(tmp.Path, "src", "new.txt")));

        string dir = service.CreateDirectory(tmp.Path, "src/sub");
        Assert.Equal("src/sub", dir);
        Assert.True(Directory.Exists(Path.Combine(tmp.Path, "src", "sub")));

        Assert.Throws<InvalidOperationException>(() => service.CreateFile(tmp.Path, "src/new.txt"));
        Assert.Throws<InvalidOperationException>(() => service.CreateDirectory(tmp.Path, "src/sub"));
        Assert.Throws<InvalidOperationException>(() => service.CreateFile(tmp.Path, "bad/../.."));
        Assert.Throws<InvalidOperationException>(() => service.CreateFile(tmp.Path, "src/name."));
    }

    [Fact]
    public void Rename_MovesFileAndDirAndRejectsCollision()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        service.CreateFile(tmp.Path, "a.txt");
        service.CreateFile(tmp.Path, "b.txt");
        service.CreateDirectory(tmp.Path, "dir");

        Assert.Equal("renamed.txt", service.Rename(tmp.Path, "a.txt", "renamed.txt"));
        Assert.True(File.Exists(Path.Combine(tmp.Path, "renamed.txt")));
        Assert.False(File.Exists(Path.Combine(tmp.Path, "a.txt")));

        Assert.Equal("dir2", service.Rename(tmp.Path, "dir", "dir2"));
        Assert.True(Directory.Exists(Path.Combine(tmp.Path, "dir2")));

        Assert.Throws<InvalidOperationException>(() => service.Rename(tmp.Path, "b.txt", "renamed.txt"));
        Assert.Throws<InvalidOperationException>(() => service.Rename(tmp.Path, "b.txt", "a/b.txt"));
        Assert.Throws<InvalidOperationException>(() => service.Rename(tmp.Path, "b.txt", ".."));
        Assert.Throws<InvalidOperationException>(() => service.Rename(tmp.Path, "", "x"));
    }

    [Fact]
    public void Delete_RemovesFileAndDirectoryRecursively()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        service.CreateFile(tmp.Path, "a.txt");
        service.CreateFile(tmp.Path, "dir/sub/b.txt");

        service.Delete(tmp.Path, "a.txt");
        Assert.False(File.Exists(Path.Combine(tmp.Path, "a.txt")));

        service.Delete(tmp.Path, "dir");
        Assert.False(Directory.Exists(Path.Combine(tmp.Path, "dir")));

        Assert.Throws<InvalidOperationException>(() => service.Delete(tmp.Path, ""));
        Assert.Throws<InvalidOperationException>(() => service.Delete(tmp.Path, "../outside"));
        Assert.Throws<FileNotFoundException>(() => service.Delete(tmp.Path, "missing.txt"));
    }

    [Fact]
    public void Copy_CopiesFileAndDirectoryRecursively()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        service.CreateFile(tmp.Path, "a.txt");
        File.WriteAllText(Path.Combine(tmp.Path, "a.txt"), "hello");
        service.CreateFile(tmp.Path, "dir/sub/b.txt");
        File.WriteAllText(Path.Combine(tmp.Path, "dir", "sub", "b.txt"), "world");

        Assert.Equal("copy/a - 副本.txt", service.Copy(tmp.Path, "a.txt", "copy/a - 副本.txt"));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(tmp.Path, "copy", "a - 副本.txt")));

        Assert.Equal("dir2", service.Copy(tmp.Path, "dir", "dir2"));
        Assert.Equal("world", File.ReadAllText(Path.Combine(tmp.Path, "dir2", "sub", "b.txt")));

        Assert.Throws<InvalidOperationException>(() => service.Copy(tmp.Path, "a.txt", "a.txt"));
        Assert.Throws<InvalidOperationException>(() => service.Copy(tmp.Path, "dir", "dir/inside"));
        Assert.Throws<InvalidOperationException>(() => service.Copy(tmp.Path, "a.txt", "copy/a - 副本.txt"));
        Assert.Throws<InvalidOperationException>(() => service.Copy(tmp.Path, "", "root-copy"));
        Assert.Throws<FileNotFoundException>(() => service.Copy(tmp.Path, "missing.txt", "x.txt"));
    }

    [Fact]
    public void Move_MovesFileAndDirectoryAndRejectsInvalidTargets()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceFileService();
        service.CreateFile(tmp.Path, "a.txt");
        File.WriteAllText(Path.Combine(tmp.Path, "a.txt"), "hello");
        service.CreateFile(tmp.Path, "dir/sub/b.txt");

        Assert.Equal("dest/a.txt", service.Move(tmp.Path, "a.txt", "dest/a.txt"));
        Assert.True(File.Exists(Path.Combine(tmp.Path, "dest", "a.txt")));
        Assert.False(File.Exists(Path.Combine(tmp.Path, "a.txt")));

        Assert.Equal("moved", service.Move(tmp.Path, "dir", "moved"));
        Assert.True(File.Exists(Path.Combine(tmp.Path, "moved", "sub", "b.txt")));
        Assert.False(Directory.Exists(Path.Combine(tmp.Path, "dir")));

        Assert.Throws<InvalidOperationException>(() => service.Move(tmp.Path, "dest/a.txt", "dest/a.txt"));
        Assert.Throws<InvalidOperationException>(() => service.Move(tmp.Path, "moved", "moved/inside"));
        Assert.Throws<InvalidOperationException>(() => service.Move(tmp.Path, "", "x"));
        Assert.Throws<FileNotFoundException>(() => service.Move(tmp.Path, "missing.txt", "x.txt"));

        service.CreateFile(tmp.Path, "dup.txt");
        Assert.Throws<InvalidOperationException>(() => service.Move(tmp.Path, "dup.txt", "dest/a.txt"));
    }
}

public class WorkspaceServiceTests
{
    [Fact]
    public void AddUpdateRemove_PersistsAcrossInstances()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        string project = Path.Combine(tmp.Path, "project-a");
        Directory.CreateDirectory(project);

        var service = new WorkspaceService(store);
        var added = service.Add(project);
        Assert.Equal("project-a", added.Name);
        Assert.NotNull(added.Color);

        var duplicate = service.Add(project);
        Assert.Equal(added.Id, duplicate.Id);
        Assert.Single(service.List());

        added.Name = "改名";
        added.StartupCommand = "claude";
        added.Icon = "🚀";
        added.Color = "#f85149";
        service.Update(added);

        var reloaded = new WorkspaceService(store);
        var item = Assert.Single(reloaded.List());
        Assert.Equal("改名", item.Name);
        Assert.Equal("claude", item.StartupCommand);
        Assert.Equal("🚀", item.Icon);
        Assert.Equal("#f85149", item.Color);

        item.Icon = "";
        reloaded.Update(item);
        Assert.Null(Assert.Single(new WorkspaceService(store).List()).Icon);

        reloaded.Remove(item.Id);
        Assert.Empty(new WorkspaceService(store).List());
    }

    [Fact]
    public void Add_RejectsMissingDirectory()
    {
        using var tmp = new TempDir();
        var service = new WorkspaceService(Path.Combine(tmp.Path, "w.json"));
        Assert.Throws<InvalidOperationException>(() => service.Add(Path.Combine(tmp.Path, "nope")));
    }

    [Fact]
    public void AddTemporary_CreatesDataDirWorkspaceAndCleansUpOnRemove()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        var service = new WorkspaceService(store);

        var first = service.AddTemporary();
        Assert.True(first.Temporary);
        Assert.Equal("临时工作区", first.Name);
        Assert.True(Directory.Exists(first.Path));
        Assert.StartsWith(Path.Combine(tmp.Path, "temp-workspaces"), first.Path, StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(Path.Combine(first.Path, "scratch.txt"), "hi");

        var second = service.AddTemporary();
        Assert.True(second.Temporary);
        Assert.Equal("临时工作区 2", second.Name);
        Assert.NotEqual(first.Path, second.Path);

        var reloaded = new WorkspaceService(store);
        Assert.True(reloaded.Get(first.Id)!.Temporary);

        reloaded.Remove(first.Id);
        Assert.False(Directory.Exists(first.Path));
        Assert.True(Directory.Exists(second.Path));

        // 普通工作空间移除时不删除磁盘目录
        string project = Path.Combine(tmp.Path, "project");
        Directory.CreateDirectory(project);
        var normal = reloaded.Add(project);
        Assert.False(normal.Temporary);
        reloaded.Remove(normal.Id);
        Assert.True(Directory.Exists(project));
    }

    [Fact]
    public void SubWorkspace_AddMoveReparent_KeepsTreeOrder()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        string blogDir = Path.Combine(tmp.Path, "blog");
        string opsDir = Path.Combine(tmp.Path, "blog-ops");
        string contentDir = Path.Combine(tmp.Path, "blog-content");
        string opsChildDir = Path.Combine(tmp.Path, "blog-ops-assistant");
        Directory.CreateDirectory(blogDir);
        Directory.CreateDirectory(opsDir);
        Directory.CreateDirectory(contentDir);
        Directory.CreateDirectory(opsChildDir);

        var service = new WorkspaceService(store);
        var blog = service.Add(blogDir);
        var ops = service.Add(opsDir, "运维", blog.Id);
        var content = service.Add(contentDir, "发文助手", blog.Id);
        Assert.Equal(blog.Id, ops.ParentId);
        Assert.Equal(blog.Id, content.ParentId);

        var list = service.List();
        Assert.Equal([blog.Id, ops.Id, content.Id], list.Select(w => w.Id).ToArray());
        Assert.Equal([0, 1, 2], list.Select(w => w.Order).ToArray());

        // 持久化保留父子关系
        var reloaded = new WorkspaceService(store);
        Assert.Equal(blog.Id, reloaded.Get(ops.Id)!.ParentId);
        Assert.Equal(blog.Id, reloaded.Get(content.Id)!.ParentId);

        // 调整兄弟顺序
        var moved = reloaded.Move(content.Id, blog.Id, ops.Id);
        Assert.Equal([blog.Id, content.Id, ops.Id], moved.Select(w => w.Id).ToArray());

        // 不能挂到自身或自己的后代下
        Assert.Throws<InvalidOperationException>(() => reloaded.Move(blog.Id, blog.Id));
        Assert.Throws<InvalidOperationException>(() => reloaded.Move(blog.Id, content.Id));

        // 三级嵌套后移出为顶级
        var opsChild = reloaded.Add(opsChildDir, "运维助理", ops.Id);
        Assert.Equal(ops.Id, opsChild.ParentId);
        var promoted = reloaded.Move(content.Id, null, null);
        Assert.Null(promoted.First(w => w.Id == content.Id).ParentId);
        Assert.Equal(content.Id, promoted[^1].Id);
        Assert.Equal(ops.Id, promoted.First(w => w.Id == opsChild.Id).ParentId);

        // 同一目录不能以不同父级重复登记
        Assert.Throws<InvalidOperationException>(() => reloaded.Add(opsDir, null, null));
    }

    [Fact]
    public void AddCategory_GroupsProjectsWithoutPath_AndPersists()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        string workbenchDir = Path.Combine(tmp.Path, "SigxorWorkbench");
        string toolboxDir = Path.Combine(tmp.Path, "Toolbox");
        Directory.CreateDirectory(workbenchDir);
        Directory.CreateDirectory(toolboxDir);

        var service = new WorkspaceService(store);
        var category = service.AddCategory("燧岚软件");
        Assert.True(category.IsCategory);
        Assert.Equal("", category.Path);
        Assert.False(category.Temporary);

        var workbench = service.Add(workbenchDir, "燧岚工作台", category.Id);
        var toolbox = service.Add(toolboxDir, "燧岚工具箱", category.Id);
        Assert.Equal(category.Id, workbench.ParentId);
        Assert.Equal(category.Id, toolbox.ParentId);

        // 分类可嵌套分类，子分类同样可以挂项目
        var sub = service.AddCategory("子分类", category.Id);
        Assert.Equal(category.Id, sub.ParentId);
        Assert.Equal(category.Id, service.Get(workbench.Id)!.ParentId);

        // 分类不接受路径更新，也不会被按路径查找命中
        category.Path = workbenchDir;
        var updated = service.Update(category);
        Assert.Equal("", updated.Path);
        Assert.Equal(workbench.Id, service.FindByPath(workbenchDir)!.Id);

        // 持久化保留分类标记与层级
        var reloaded = new WorkspaceService(store);
        var reloadedCategory = reloaded.Get(category.Id)!;
        Assert.True(reloadedCategory.IsCategory);
        Assert.Equal("", reloadedCategory.Path);
        Assert.Equal(category.Id, reloaded.Get(workbench.Id)!.ParentId);
        Assert.Equal(category.Id, reloaded.Get(sub.Id)!.ParentId);

        // 把项目移入/移出分类
        var moved = reloaded.Move(toolbox.Id, sub.Id, null);
        Assert.Equal(sub.Id, moved.First(w => w.Id == toolbox.Id).ParentId);
        var promoted = reloaded.Move(workbench.Id, null, null);
        Assert.Null(promoted.First(w => w.Id == workbench.Id).ParentId);

        // 移除分类级联移除其下所有节点，普通目录不被删除
        var removed = reloaded.Remove(category.Id);
        Assert.Contains(removed, w => w.Id == sub.Id);
        Assert.Contains(removed, w => w.Id == toolbox.Id);
        Assert.Equal(workbench.Id, Assert.Single(reloaded.List()).Id);
        Assert.True(Directory.Exists(workbenchDir));
    }

    [Fact]
    public void Load_KeepsCategoryWithoutPath_ButDropsPathlessProjects()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        File.WriteAllText(store, """
        [
          {"id":"cat","name":"分类","path":"","isCategory":true,"order":0},
          {"id":"bad","name":"无路径项目","path":"","order":1},
          {"id":"cat2","name":"旧分类","path":"C:/ignored","isCategory":true,"order":2}
        ]
        """);
        var list = new WorkspaceService(store).List();
        Assert.Equal(["cat", "cat2"], list.Select(w => w.Id).ToArray());
        Assert.All(list, w => Assert.True(w.IsCategory));
        Assert.All(list, w => Assert.Equal("", w.Path));
    }

    [Fact]
    public void Remove_CascadesToDescendants()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        string rootDir = Path.Combine(tmp.Path, "root");
        string childDir = Path.Combine(tmp.Path, "child");
        string grandDir = Path.Combine(tmp.Path, "grand");
        string otherDir = Path.Combine(tmp.Path, "other");
        Directory.CreateDirectory(rootDir);
        Directory.CreateDirectory(childDir);
        Directory.CreateDirectory(grandDir);
        Directory.CreateDirectory(otherDir);

        var service = new WorkspaceService(store);
        var root = service.Add(rootDir);
        var child = service.Add(childDir, null, root.Id);
        var grand = service.Add(grandDir, null, child.Id);
        var other = service.Add(otherDir);

        var removed = service.Remove(root.Id);
        Assert.Equal(3, removed.Count);
        Assert.Contains(removed, w => w.Id == grand.Id);
        Assert.Equal(other.Id, Assert.Single(service.List()).Id);
        Assert.Equal(other.Id, Assert.Single(new WorkspaceService(store).List()).Id);
    }

    [Fact]
    public void Load_RepairsInvalidAndCyclicParentLinks()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        File.WriteAllText(store, """
        [
          {"id":"a","name":"A","path":"C:/a","parentId":"missing","order":0},
          {"id":"b","name":"B","path":"C:/b","parentId":"b","order":1},
          {"id":"c","name":"C","path":"C:/c","parentId":"d","order":2},
          {"id":"d","name":"D","path":"C:/d","parentId":"c","order":3}
        ]
        """);

        var list = new WorkspaceService(store).List();
        Assert.Equal(4, list.Count);
        var ids = list.Select(w => w.Id).ToHashSet();
        foreach (var ws in list)
        {
            Assert.NotEqual(ws.Id, ws.ParentId);
            if (ws.ParentId is not null)
                Assert.Contains(ws.ParentId, ids);
        }
        Assert.Null(list.First(w => w.Id == "a").ParentId);
        Assert.Null(list.First(w => w.Id == "b").ParentId);
        Assert.Equal([0, 1, 2, 3], list.Select(w => w.Order).ToArray());
    }

    [Fact]
    public void ImportIcon_CopiesSupportedImageAndCleansUp()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        string project = Path.Combine(tmp.Path, "project-icon");
        Directory.CreateDirectory(project);
        string png = Path.Combine(tmp.Path, "logo.png");
        File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47]);

        var service = new WorkspaceService(store);
        var ws = service.Add(project);

        string icon = service.ImportIcon(png);
        Assert.StartsWith("img:", icon);
        string iconFile = Path.Combine(tmp.Path, "icons", icon["img:".Length..]);
        Assert.True(File.Exists(iconFile));

        ws.Icon = icon;
        service.Update(ws);
        Assert.Equal(icon, Assert.Single(new WorkspaceService(store).List()).Icon);

        // 换成 emoji 时删除旧图片文件
        ws.Icon = "🚀";
        service.Update(ws);
        Assert.False(File.Exists(iconFile));

        // 移除工作空间时删除其图片图标
        string icon2 = service.ImportIcon(png);
        string iconFile2 = Path.Combine(tmp.Path, "icons", icon2["img:".Length..]);
        ws.Icon = icon2;
        service.Update(ws);
        service.Remove(ws.Id);
        Assert.False(File.Exists(iconFile2));

        string bad = Path.Combine(tmp.Path, "logo.txt");
        File.WriteAllText(bad, "not an image");
        Assert.Throws<InvalidOperationException>(() => service.ImportIcon(bad));
        Assert.Throws<InvalidOperationException>(() => service.ImportIcon(Path.Combine(tmp.Path, "missing.png")));
    }

    [Fact]
    public void Icon_NormalizeRejectsTraversal()
    {
        Assert.Null(WorkspaceIcon.Normalize("img:../evil.png"));
        Assert.Null(WorkspaceIcon.Normalize("img:..\\evil.png"));
        Assert.Null(WorkspaceIcon.Normalize("img:evil.exe"));
        Assert.Equal("img:abc.svg", WorkspaceIcon.Normalize("img:abc.svg"));
        Assert.Equal("🚀", WorkspaceIcon.Normalize(" 🚀 "));
    }
}
