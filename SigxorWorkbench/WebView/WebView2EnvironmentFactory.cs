using System.IO;
using Microsoft.Web.WebView2.Core;

namespace SigxorWorkbench.Host.WebView;

/// <summary>
/// 全进程共用一个 WebView2 Environment / 用户数据目录，便于浏览器进程复用。
/// Environment 在进程内常驻：主窗口始终持有一份引用，且同一 UserDataFolder
/// 上不允许存在第二个 Environment，不能因为计数归零就把它丢掉。
/// </summary>
internal static class WebView2EnvironmentFactory
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static CoreWebView2Environment? _shared;
    private static string? _userDataFolder;
    private static int _activeWebViews;

    /// <summary>
    /// 主 SPA 与托盘工具共用的精简 Chromium 参数：关掉扩展/同步/后台联网等。
    /// 不再启用 low-end 模式，给 Vue + Element Plus 留足够的 JS 堆。
    /// </summary>
    private static readonly string BrowserArgs = string.Join(' ',
        "--renderer-process-limit=3",
        "--js-flags=--max-old-space-size=512",
        "--disable-extensions",
        "--disable-component-extensions-with-background-pages",
        "--disable-background-networking",
        "--disable-background-timer-throttling",
        "--disable-backgrounding-occluded-windows",
        "--disable-breakpad",
        "--disable-client-side-phishing-detection",
        "--disable-default-apps",
        "--disable-domain-reliability",
        "--disable-features=TranslateUI,AudioServiceOutOfProcess,IsolateOrigins,site-per-process",
        "--disable-hang-monitor",
        "--disable-ipc-flooding-protection",
        "--disable-popup-blocking",
        "--disable-prompt-on-repost",
        "--disable-renderer-backgrounding",
        "--disable-sync",
        "--metrics-recording-only",
        "--no-first-run",
        "--no-default-browser-check");

    public static string UserDataFolder =>
        _userDataFolder ??= ResolveUserDataFolder();

    private static string ResolveUserDataFolder()
    {
        // 自检探针用临时目录，避免与正在运行的主程序争抢同一个 UDF。
        string? custom = Environment.GetEnvironmentVariable("SIGXORWORKBENCH_WEBVIEW2_USER_DATA_FOLDER");
        if (!string.IsNullOrWhiteSpace(custom))
            return custom.Trim();
        return Path.Combine(SigxorWorkbench.Core.AppPaths.LocalDataDirectory, "WebView2");
    }

    public static async Task<CoreWebView2Environment> GetSharedAsync()
    {
        if (_shared is not null)
            return _shared;

        await Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_shared is not null)
                return _shared;

            Directory.CreateDirectory(UserDataFolder);
            var options = new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = BrowserArgs,
                AreBrowserExtensionsEnabled = false,
            };
            _shared = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: UserDataFolder,
                options: options).ConfigureAwait(false);
            return _shared;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>某个 WebView 已成功 EnsureCoreWebView2。</summary>
    public static void AddRef() => Interlocked.Increment(ref _activeWebViews);

    /// <summary>某个 WebView 已销毁。</summary>
    public static void Release()
    {
        if (Interlocked.Decrement(ref _activeWebViews) >= 0)
            return;

        // 防御重复 Release：计数不允许变成负数。
        Interlocked.Exchange(ref _activeWebViews, 0);
    }
}
