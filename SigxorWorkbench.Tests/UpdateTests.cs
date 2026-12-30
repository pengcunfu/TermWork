using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using SigxorWorkbench.Core;
using SigxorWorkbench.Core.Updates;

namespace SigxorWorkbench.Tests;

public class UpdateServiceTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(_respond(request));
    }

    private static UpdateService Service(string json, string currentVersion = "1.2.3", HttpStatusCode status = HttpStatusCode.OK)
    {
        var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        }));
        return new UpdateService("https://example.test/latest.json", currentVersion, client);
    }

    private static string Sha256(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    [Fact]
    public async Task CheckForUpdates_NewerVersion_ReturnsInfo()
    {
        var service = Service("""
            {"version":"1.3.0","url":"https://example.test/SigxorWorkbench-1.3.0-win-x64.exe","sha256":"ABCDEF","notes":"更新说明"}
            """);

        UpdateInfo? info = await service.CheckForUpdatesAsync();

        Assert.NotNull(info);
        Assert.Equal("1.3.0", info!.Version);
        Assert.Equal("https://example.test/SigxorWorkbench-1.3.0-win-x64.exe", info.DownloadUrl);
        Assert.Equal("ABCDEF", info.Sha256);
        Assert.Equal("更新说明", info.Notes);
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1.2.2")]
    public async Task CheckForUpdates_SameOrOlder_ReturnsNull(string manifestVersion)
    {
        var service = Service($$"""
            {"version":"{{manifestVersion}}","url":"https://example.test/app.exe","sha256":"abc"}
            """);

        Assert.Null(await service.CheckForUpdatesAsync());
    }

    [Fact]
    public async Task CheckForUpdates_HttpError_ThrowsFriendlyChineseMessage()
    {
        var service = Service("not found", status: HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckForUpdatesAsync());
        Assert.StartsWith("无法解析更新清单", ex.Message);
    }

    [Fact]
    public async Task CheckForUpdates_InvalidJson_ThrowsFriendlyChineseMessage()
    {
        var service = Service("{not json");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckForUpdatesAsync());
        Assert.StartsWith("无法解析更新清单", ex.Message);
    }

    [Theory]
    [InlineData("""{"url":"https://example.test/app.exe","sha256":"abc"}""", "缺少版本号")]
    [InlineData("""{"version":"1.3.0","sha256":"abc"}""", "缺少下载地址")]
    [InlineData("""{"version":"1.3.0","url":"https://example.test/app.exe"}""", "缺少 SHA256")]
    [InlineData("""{"version":"beta","url":"https://example.test/app.exe","sha256":"abc"}""", "无法比较")]
    public async Task CheckForUpdates_MissingOrInvalidFields_ThrowsChineseMessage(string json, string expected)
    {
        var service = Service(json);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CheckForUpdatesAsync());
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public async Task Download_VerifiesSha256AndReportsProgress()
    {
        byte[] payload = Encoding.UTF8.GetBytes("new-version-binary");
        string hash = Sha256(payload);
        var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        }));
        var service = new UpdateService("https://example.test/latest.json", "1.2.3", client);
        var info = new UpdateInfo("1.3.0", "https://example.test/SigxorWorkbench-1.3.0-win-x64.exe", hash);

        using var dir = new TempDir();
        var reports = new List<UpdateProgress>();
        string path = await service.DownloadAsync(info, new Progress<UpdateProgress>(reports.Add), default, dir.Path);

        Assert.True(File.Exists(path));
        Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        Assert.Equal(UpdateService.FileNameFor("1.3.0"), Path.GetFileName(path));
    }

    [Fact]
    public async Task Download_ShaMismatch_DeletesFileAndThrows()
    {
        byte[] payload = Encoding.UTF8.GetBytes("tampered");
        var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(payload),
        }));
        var service = new UpdateService("https://example.test/latest.json", "1.2.3", client);
        var info = new UpdateInfo("1.3.0", "https://example.test/SigxorWorkbench-1.3.0-win-x64.exe", new string('0', 64));

        using var dir = new TempDir();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DownloadAsync(info, null, default, dir.Path));

        Assert.Contains("SHA256 校验失败", ex.Message);
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void FileNameFor_SanitizesVersion()
    {
        Assert.Equal("SigxorWorkbench-1.3.0-win-x64.exe", UpdateService.FileNameFor("1.3.0"));
        Assert.Equal("SigxorWorkbench-1.3.0-beta_1-win-x64.exe", UpdateService.FileNameFor("1.3.0-beta 1"));
    }

    [Fact]
    public void StartupArguments_ParseUpdateNotice()
    {
        Assert.Null(StartupArguments.ParseUpdateNotice([]));
        Assert.Null(StartupArguments.ParseUpdateNotice(["--open", "C:\\work"]));

        var updated = StartupArguments.ParseUpdateNotice(["--updated-to", "1.3.0"]);
        Assert.Equal(new StartupNotice("updated", null, "1.3.0"), updated);

        var rollback = StartupArguments.ParseUpdateNotice(["--rollback-from", "1.3.0", "--rollback-to", "1.2.3"]);
        Assert.Equal(new StartupNotice("rollback", "1.3.0", "1.2.3"), rollback);

        var manual = StartupArguments.ParseUpdateNotice(["--manual-rollback"]);
        Assert.Equal(new StartupNotice("manualRollback", null, null), manual);

        Assert.True(StartupArguments.IsUpdaterMode(["--updater", "apply"]));
        Assert.False(StartupArguments.IsUpdaterMode(["--open", "C:\\work"]));
    }
}
