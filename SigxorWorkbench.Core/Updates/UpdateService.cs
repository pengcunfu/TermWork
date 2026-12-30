using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SigxorWorkbench.Core.Updates;

/// <summary>一次可用的更新：新版本号 + 单文件 exe 下载地址 + 期望 SHA256（来自 latest.json 清单）。</summary>
public sealed record UpdateInfo(string Version, string DownloadUrl, string? Sha256, string? Notes = null);

/// <summary>下载进度：百分比（0..100）与已下载/总字节数。</summary>
public readonly record struct UpdateProgress(int Percent, long Received, long Total);

/// <summary>
/// 自研版本自更新服务：读取 GitHub Releases 的 latest.json 清单 → 下载单文件 exe（SHA256 校验）
/// → 交给内嵌更新器替换并重启。
/// 更新源走 github.com 的 /releases/latest/download/ 静态地址，不调用 api.github.com，
/// 避免未认证 API 的 60 次/小时限流。可用环境变量 SIGXORWORKBENCH_UPDATE_MANIFEST 覆盖清单地址（本地联调用）。
/// </summary>
public sealed class UpdateService
{
    public const string AppId = "SigxorWorkbench";
    public const string Runtime = "win-x64";
    public const string DefaultManifestUrl =
        "https://github.com/pengcunfu/sigxor-workbench/releases/latest/download/latest.json";
    public const string ManifestEnvVar = "SIGXORWORKBENCH_UPDATE_MANIFEST";

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly string? _manifestUrl;
    private readonly string? _currentVersion;

    public UpdateService(string? manifestUrl = null, string? currentVersion = null, HttpClient? httpClient = null)
    {
        _manifestUrl = manifestUrl;
        _currentVersion = currentVersion;
        _http = httpClient ?? CreateHttpClient();
    }

    /// <summary>当前版本（如 1.2.3）。</summary>
    public string CurrentVersion => _currentVersion ?? VersionInfo.Current;

    /// <summary>实际使用的清单地址：构造参数 &gt; 环境变量 &gt; GitHub Releases 默认地址。</summary>
    public string ManifestUrl
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_manifestUrl))
                return _manifestUrl;
            string? env = Environment.GetEnvironmentVariable(ManifestEnvVar);
            return string.IsNullOrWhiteSpace(env) ? DefaultManifestUrl : env.Trim();
        }
    }

    /// <summary>检查更新；已是最新返回 null。异常向上抛，由调用方转友好提示。</summary>
    public async Task<UpdateInfo?> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        string url = ManifestUrl;

        // 网络/HTTP 错误（HttpRequestException）、超时或 JSON 解析失败统一转为友好中文提示，
        // 避免把原始英文异常（如 404）泄漏给界面。
        UpdateManifest manifest;
        try
        {
            string json = await _http.GetStringAsync(url, ct).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<UpdateManifest>(json, JsonOpts)
                ?? throw new JsonException("清单内容为 null");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            throw new InvalidOperationException($"无法解析更新清单：{url}", ex);
        }

        string newVer = manifest.Version?.Trim().TrimStart('v', 'V') ?? "";
        if (newVer.Length == 0)
            throw new InvalidOperationException("更新清单缺少版本号");

        if (!Version.TryParse(newVer, out Version? nv) || !Version.TryParse(CurrentVersion, out Version? cv))
            throw new InvalidOperationException($"版本号无法比较：{newVer} vs {CurrentVersion}");
        if (nv <= cv)
            return null;

        if (string.IsNullOrWhiteSpace(manifest.Url))
            throw new InvalidOperationException("更新清单缺少下载地址");
        if (string.IsNullOrWhiteSpace(manifest.Sha256))
            throw new InvalidOperationException("更新清单缺少 SHA256 校验值");

        return new UpdateInfo(newVer, manifest.Url.Trim(), manifest.Sha256.Trim(), manifest.Notes);
    }

    /// <summary>下载新版本 exe 到临时目录，SHA256 校验通过后返回本地路径；progress 为 0..100。</summary>
    public async Task<string> DownloadAsync(
        UpdateInfo info,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken ct = default,
        string? destinationDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(info.Sha256))
            throw new InvalidOperationException("更新清单缺少 SHA256 校验值");

        string dir = destinationDirectory ?? Path.Combine(Path.GetTempPath(), $"{AppId}-update");
        Directory.CreateDirectory(dir);
        string dest = Path.Combine(dir, FileNameFor(info.Version));

        long total;
        long received = 0;
        try
        {
            using HttpResponseMessage resp = await _http
                .GetAsync(info.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            total = resp.Content.Headers.ContentLength ?? 0;

            await using Stream stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using FileStream fs = File.Create(dest);
            byte[] buffer = new byte[81920];
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                received += n;
                int percent = total > 0 ? (int)Math.Min(100, received * 100 / total) : 0;
                progress?.Report(new UpdateProgress(percent, received, total));
            }
            if (total <= 0)
                progress?.Report(new UpdateProgress(100, received, received));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            TryDelete(dest);
            throw new InvalidOperationException($"下载更新失败：{ex.Message}", ex);
        }

        string actual;
        await using (FileStream fs = File.OpenRead(dest))
            actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false)).ToLowerInvariant();

        string expected = info.Sha256.Trim().ToLowerInvariant();
        if (!string.Equals(actual, expected, StringComparison.Ordinal))
        {
            TryDelete(dest);
            throw new InvalidOperationException($"SHA256 校验失败：期望 {expected}，实际 {actual}");
        }

        return dest;
    }

    /// <summary>下载文件名约定：SigxorWorkbench-{version}-win-x64.exe。</summary>
    public static string FileNameFor(string version)
    {
        var safe = new string(version.Trim().Select(ch =>
            char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_').ToArray());
        return $"{AppId}-{safe}-{Runtime}.exe";
    }

    /// <summary>启动内嵌更新器（当前 exe 的第二个进程）执行替换；调用方随后请求本进程干净退出。</summary>
    public static Process StartApply(string stagedPath, string newVersion, string? currentVersion = null)
    {
        string exe = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法定位当前程序路径");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add("--updater");
        psi.ArgumentList.Add("apply");
        psi.ArgumentList.Add("--newExe");
        psi.ArgumentList.Add(stagedPath);
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("--to");
        psi.ArgumentList.Add(newVersion);
        psi.ArgumentList.Add("--from");
        psi.ArgumentList.Add(currentVersion ?? VersionInfo.Current);
        return Process.Start(psi) ?? throw new InvalidOperationException("无法启动更新器");
    }

    /// <summary>启动内嵌更新器恢复上一版本备份；调用方随后请求本进程干净退出。</summary>
    public static Process StartRollback()
    {
        string exe = Environment.ProcessPath
            ?? throw new InvalidOperationException("无法定位当前程序路径");
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add("--updater");
        psi.ArgumentList.Add("rollback");
        psi.ArgumentList.Add("--pid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        return Process.Start(psi) ?? throw new InvalidOperationException("无法启动回滚器");
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"{AppId}-Update/1.0");
        return client;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private sealed class UpdateManifest
    {
        [JsonPropertyName("version")] public string? Version { get; set; }
        [JsonPropertyName("url")] public string? Url { get; set; }
        [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
        [JsonPropertyName("notes")] public string? Notes { get; set; }
    }
}
