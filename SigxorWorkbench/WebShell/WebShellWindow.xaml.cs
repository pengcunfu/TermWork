using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using SigxorWorkbench.Core;
using SigxorWorkbench.Core.Session;
using SigxorWorkbench.Core.Services;
using SigxorWorkbench.Host.Infrastructure;
using SigxorWorkbench.Host.WebView;
using Microsoft.Web.WebView2.Core;
using WebView2 = Microsoft.Web.WebView2.Wpf.WebView2;

namespace SigxorWorkbench.Host.WebShell;

/// <summary>主窗口：无边框 WPF 薄宿主 + 一个 WebView2 承载 Vue 界面。</summary>
public partial class WebShellWindow : Window
{
    public const string AppHost = "sigxorworkbench.local";
    public const string AppOrigin = "https://sigxorworkbench.local";

    private readonly WebView2 _browser = new();
    private Task? _initializeTask;
    private WebShellBridge? _bridge;
    private WebResourceServer? _resources;
    private bool _environmentHeld;
    private bool _allowClose;
    private bool _closeConfirmed;
    private string? _lastFailure;
    private bool _restoreMaximized;
    private DispatcherTimer? _saveStateTimer;
    private readonly SystemNotifier _notifier = new();
    private readonly NotificationSoundPlayer _notificationSound = new();
    private string? _lastNotifySessionId;

    private const uint FlashAll = 0x00000003;
    private const uint FlashTimerNoForeground = 0x0000000C;
    private const int SW_RESTORE = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public IntPtr Hwnd;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);

    public WebShellWindow()
    {
        InitializeComponent();
        // 任务栏 / Alt-Tab / 任务管理器里的窗口名带上开发标记，便于与正式版区分
        if (IsDevMode)
            Title = "燧岚工作台 [开发模式]";
        // WebView2 默认背景是白色：在页面首帧绘制前会露出一整块白屏。
        // 设为与窗口背景一致的深色，窗口显示即露出 WebView，加载在页面内完成。
        _browser.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0xFF, 0x1E, 0x1E, 0x1E);
        // 外部文件拖放主通道是页面 DOM drop + postMessageWithAdditionalObjects（WebView2 读取 File 的真实路径），
        // 必须保持 AllowExternalDrop 开启，否则页面内文件树等内部拖拽也会一并失效。
        // 同时在 WPF 侧挂一份 FileDrop 兜底：若拖放没被 WebView2 接管，宿主直接读资源管理器给出的绝对路径，
        // 带坐标通知页面插入到对应终端窗格。
        _browser.AllowExternalDrop = true;
        _browser.AllowDrop = true;
        _browser.DragEnter += OnBrowserDragEnter;
        _browser.DragOver += OnBrowserDragOver;
        _browser.DragLeave += OnBrowserDragLeave;
        _browser.Drop += OnBrowserDrop;
        BrowserHost.Children.Add(_browser);

        SourceInitialized += (_, _) => FramelessWindowFrame.Apply(this);
        StateChanged += (_, _) =>
        {
            PostWindowState();
            ScheduleSaveWindowState();
        };
        Activated += (_, _) => StopTaskbarFlash();

        // 无边框窗口去掉系统标题栏后，WindowStartupLocation 的居中会包含不存在的标题栏
        // 高度，导致窗口偏下；这里按工作区手动居中，有上次窗口状态时恢复上次位置与尺寸。
        WindowStartupLocation = WindowStartupLocation.Manual;
        RestoreOrCenter();

        LocationChanged += (_, _) => ScheduleSaveWindowState();
        SizeChanged += (_, _) => ScheduleSaveWindowState();
        _notifier.Clicked += OnNotificationClicked;
    }

    private void RestoreOrCenter()
    {
        WindowPlacement? saved = CoreServices.WindowStates.Load();
        if (saved is not null && IsPlacementVisible(saved))
        {
            Width = Math.Max(MinWidth, saved.Width);
            Height = Math.Max(MinHeight, saved.Height);
            Left = saved.Left;
            Top = saved.Top;
            _restoreMaximized = saved.Maximized;
            return;
        }

        var area = SystemParameters.WorkArea;
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    /// <summary>上次窗口所在显示器可能已断开：标题栏至少要有一部分落在虚拟屏幕内。</summary>
    private static bool IsPlacementVisible(WindowPlacement placement)
    {
        double virtualLeft = SystemParameters.VirtualScreenLeft;
        double virtualTop = SystemParameters.VirtualScreenTop;
        double virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        double virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;
        double right = placement.Left + placement.Width;
        double bottom = placement.Top + placement.Height;

        return right > virtualLeft + 80
            && placement.Left < virtualRight - 80
            && bottom > virtualTop + 60
            && placement.Top < virtualBottom - 40;
    }

    private void ScheduleSaveWindowState()
    {
        if (_saveStateTimer is null)
        {
            _saveStateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _saveStateTimer.Tick += (_, _) =>
            {
                _saveStateTimer?.Stop();
                SaveWindowState();
            };
        }
        _saveStateTimer.Stop();
        _saveStateTimer.Start();
    }

    private void SaveWindowState()
    {
        try
        {
            WindowState state = WindowState;
            if (state == WindowState.Minimized)
                return;

            // 最大化时 Left/Top/Width/Height 是最大化后的值，还原尺寸要从 RestoreBounds 取。
            Rect bounds = state == WindowState.Normal
                ? new Rect(Left, Top, Width, Height)
                : RestoreBounds;
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
                return;

            CoreServices.WindowStates.Save(new WindowPlacement(
                bounds.Left,
                bounds.Top,
                bounds.Width,
                bounds.Height,
                state == WindowState.Maximized));
        }
        catch
        {
            // 窗口状态保存失败不影响关闭流程
        }
    }

    public event EventHandler? BridgeReady;

    internal WebShellBridge? Bridge => _bridge;

    public bool IsBridgeReady => _bridge?.IsReady == true;

    public string? LastFailure => _lastFailure;

    /// <summary>开发模式：设置 SIGXORWORKBENCH_WEBUI_URL 指向 Vite dev server 时直接从那里加载界面。</summary>
    public static string DevWebUiUrl =>
        Environment.GetEnvironmentVariable("SIGXORWORKBENCH_WEBUI_URL")?.Trim() ?? "";

    /// <summary>开发模式：Debug 构建（make run）或设置了 SIGXORWORKBENCH_WEBUI_URL。正式发布用 Release 构建，为 false。</summary>
    public static bool IsDevMode { get; } =
#if DEBUG
        true;
#else
        DevWebUiUrl.Length > 0;
#endif

    public bool IsTrustedOrigin(string? source)
    {
        if (string.IsNullOrWhiteSpace(source) || !Uri.TryCreate(source, UriKind.Absolute, out Uri? uri))
            return false;
        if (uri.Scheme == Uri.UriSchemeHttps && string.Equals(uri.Host, AppHost, StringComparison.OrdinalIgnoreCase))
            return true;

        string dev = DevWebUiUrl;
        if (dev.Length > 0 && Uri.TryCreate(dev, UriKind.Absolute, out Uri? devUri))
        {
            return uri.Scheme == devUri.Scheme
                && string.Equals(uri.Host, devUri.Host, StringComparison.OrdinalIgnoreCase)
                && uri.Port == devUri.Port;
        }
        return false;
    }

    public void MinimizeWindow() => WindowState = WindowState.Minimized;

    public bool ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        return WindowState == WindowState.Maximized;
    }

    public void CloseWindow(bool force = false)
    {
        if (force)
            _closeConfirmed = true;
        Close();
    }

    /// <summary>Claude Code 需要确认或运行完成时：发系统通知，不在前台则闪烁任务栏，并播放提示音。</summary>
    public void NotifyWindow(string kind, string title, string body, string? sessionId = null)
    {
        _lastNotifySessionId = sessionId;
        if (!IsActive || WindowState == WindowState.Minimized)
            FlashTaskbar();
        _notifier.Show(kind, title, body);
        // attention 与 done 使用不同的合成音效，不看屏幕也能分辨
        _notificationSound.Play(kind);
    }

    /// <summary>点击系统通知：把窗口带到前台，并让前端跳转到对应的终端窗格。</summary>
    private void OnNotificationClicked()
    {
        ActivateFromNotification();
        if (!string.IsNullOrEmpty(_lastNotifySessionId))
            _bridge?.PostEvent("window.notificationClicked", new { sessionId = _lastNotifySessionId });
    }

    /// <summary>启动时由 --open 传入、等待前端就绪后打开的目录。</summary>
    public string? PendingOpenPath { get; set; }

    /// <summary>更新器传入的启动提示（已更新 / 已回滚），前端就绪后提示用户。</summary>
    public StartupNotice? StartupNotice { get; set; }

    /// <summary>取出并清空启动目录（前端 app.ready 时消费一次）。</summary>
    public string? ConsumePendingOpenPath()
    {
        string? path = PendingOpenPath;
        PendingOpenPath = null;
        return path;
    }

    /// <summary>已运行实例收到再次启动请求：把窗口激活到前台。</summary>
    public void RequestActivate() => ActivateFromNotification();

    /// <summary>已运行实例收到「在燧岚工作台打开」请求：激活窗口并通知前端切换工作空间。</summary>
    public void RequestOpenWorkspace(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        ActivateFromNotification();
        if (_bridge is { IsReady: true })
            _bridge.PostEvent("workspace.openRequested", new { path });
        else
            PendingOpenPath = path;
    }

    private void ActivateFromNotification()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (WindowState == WindowState.Minimized)
        {
            if (handle != IntPtr.Zero)
                ShowWindow(handle, SW_RESTORE);
            else
                WindowState = WindowState.Normal;
        }
        Show();
        Activate();
        if (handle != IntPtr.Zero)
            SetForegroundWindow(handle);
        StopTaskbarFlash();
    }

    private void FlashTaskbar()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;
        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Hwnd = handle,
            Flags = FlashAll | FlashTimerNoForeground,
            Count = uint.MaxValue,
            Timeout = 0,
        };
        FlashWindowEx(ref info);
    }

    private void StopTaskbarFlash()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;
        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Hwnd = handle,
            Flags = 0,
        };
        FlashWindowEx(ref info);
    }

    /// <summary>由 bridge 在 RPC 返回后调度，避免消息处理期间进入模态移动循环。</summary>
    public void BeginWindowDrag() => FramelessWindowFrame.BeginDrag(this);

    /// <summary>由 bridge 在 RPC 返回后调度，按边/角进入系统缩放循环。</summary>
    public void BeginWindowResize(string edge) => FramelessWindowFrame.BeginResize(this, edge);

    private void PostWindowState()
    {
        _bridge?.PostEvent("window.stateChanged", new
        {
            state = WindowState switch
            {
                WindowState.Minimized => "minimized",
                WindowState.Maximized => "maximized",
                _ => "normal",
            },
            maximized = WindowState == WindowState.Maximized,
        });
    }

    public Task InitializeAsync() => _initializeTask ??= InitializeCoreAsync();

    private async Task InitializeCoreAsync()
    {
        try
        {
            try
            {
                string? version = CoreWebView2Environment.GetAvailableBrowserVersionString();
                if (string.IsNullOrWhiteSpace(version))
                    throw new InvalidOperationException("缺少 WebView2 运行时，请安装 Microsoft Edge WebView2 Runtime 后重试。");
            }
            catch (Exception ex)
            {
                ShowFailure("缺少系统组件", ex.Message);
                return;
            }

            CoreWebView2Environment environment = await WebView2EnvironmentFactory.GetSharedAsync().ConfigureAwait(true);
            Task ensureTask = _browser.EnsureCoreWebView2Async(environment);
            Task completed = await Task.WhenAny(ensureTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(true);
            if (!ReferenceEquals(completed, ensureTask))
                throw new TimeoutException("界面初始化超时（10 秒）。请检查是否有另一个 SigxorWorkbench 实例占用同一用户数据目录。");
            await ensureTask.ConfigureAwait(true);

            CoreWebView2 core = _browser.CoreWebView2 ?? throw new InvalidOperationException("界面核心未就绪");
            WebView2EnvironmentFactory.AddRef();
            _environmentHeld = true;

            ConfigureCore(core);

            _resources = new WebResourceServer(environment, ResolveWorkspaceFile, ResolveIconFile, ResolveSkillFile);
            _resources.Attach(core);

            _bridge = new WebShellBridge(core, this);
            _bridge.Attach();
            _ = _bridge.Ready.ContinueWith(
                _ => Dispatcher.BeginInvoke(new Action(() =>
                {
                    PostWindowState();
                    BridgeReady?.Invoke(this, EventArgs.Empty);
                })),
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnRanToCompletion,
                TaskScheduler.Default);

            core.SetVirtualHostNameToFolderMapping(AppHost, WebUiAssets.Root, CoreWebView2HostResourceAccessKind.Allow);

            core.Navigate(string.IsNullOrEmpty(DevWebUiUrl) ? $"{AppOrigin}/index.html" : DevWebUiUrl);
        }
        catch (Exception ex)
        {
            App.LogError(ex);
            ShowFailure("界面启动失败", ex.Message);
        }
    }

    /// <summary>files.local 解析器：只允许访问已登记工作空间内的文件。</summary>
    private string? ResolveWorkspaceFile(string workspaceId, string relativePath)
    {
        try
        {
            var workspace = SigxorWorkbench.Core.Services.CoreServices.Workspaces.Get(workspaceId);
            if (workspace is null || workspace.IsCategory)
                return null;
            return SigxorWorkbench.Core.Files.Services.WorkspaceFileService.ResolvePath(workspace.Path, relativePath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>files.local/skill 解析器：只允许访问技能根目录内由技能目录名校验过的文件。</summary>
    private string? ResolveSkillFile(string workspaceId, string source, string dirName, string relativePath)
    {
        try
        {
            var workspace = SigxorWorkbench.Core.Services.CoreServices.Workspaces.Get(workspaceId);
            if (workspace is null || workspace.IsCategory)
                return null;
            string? workspacePath = string.Equals(source, "project", StringComparison.OrdinalIgnoreCase)
                ? workspace.Path
                : null;
            return SigxorWorkbench.Core.Services.CoreServices.ClaudeSkills.ResolveMediaFile(
                workspacePath, source, dirName, relativePath);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>files.local/icon 解析器：只允许访问应用图标目录内的合法图片文件名。</summary>
    private string? ResolveIconFile(string name)
    {
        try
        {
            string? fileName = SigxorWorkbench.Core.Workspaces.Models.WorkspaceIcon.GetImageFileName(
                SigxorWorkbench.Core.Workspaces.Models.WorkspaceIcon.ImagePrefix + name);
            if (fileName is null)
                return null;
            string path = Path.Combine(SigxorWorkbench.Core.AppPaths.IconsDirectory, fileName);
            return File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private DateTime _lastExternalDragPost = DateTime.MinValue;
    private bool _externalDragActive;

    private void OnBrowserDragEnter(object sender, DragEventArgs e) => HandleBrowserDragOver(e);

    private void OnBrowserDragOver(object sender, DragEventArgs e) => HandleBrowserDragOver(e);

    private void HandleBrowserDragOver(DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
        _externalDragActive = true;
        // 拖拽经过时坐标变化很频繁，限流后再通知页面，避免挤占 WebMessage 通道
        DateTime now = DateTime.UtcNow;
        if ((now - _lastExternalDragPost).TotalMilliseconds < 40)
            return;
        _lastExternalDragPost = now;
        Point point = ToViewportPoint(e);
        _bridge?.PostEvent("terminal.externalDragOver", new { x = point.X, y = point.Y });
    }

    private void OnBrowserDragLeave(object sender, DragEventArgs e)
    {
        if (!_externalDragActive)
            return;
        _externalDragActive = false;
        _bridge?.PostEvent("terminal.externalDragLeave", new { });
    }

    private void OnBrowserDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;
        e.Handled = true;
        _externalDragActive = false;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] raw)
            return;
        var paths = new List<string>(raw.Length);
        foreach (string path in raw)
        {
            if (!string.IsNullOrWhiteSpace(path))
                paths.Add(path);
        }
        if (paths.Count == 0)
            return;
        Point point = ToViewportPoint(e);
        _bridge?.PostEvent("terminal.filesDropped", new { paths, x = point.X, y = point.Y });
    }

    /// <summary>把 WPF 逻辑像素坐标换算为页面视口 CSS 像素坐标。</summary>
    private Point ToViewportPoint(DragEventArgs e)
    {
        Point point = e.GetPosition(_browser);
        double zoom = _browser.ZoomFactor;
        if (zoom <= 0)
            zoom = 1;
        return new Point(point.X / zoom, point.Y / zoom);
    }

    private void ConfigureCore(CoreWebView2 core)
    {
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = Debugger.IsAttached
            || string.Equals(Environment.GetEnvironmentVariable("SIGXORWORKBENCH_WEBUI_DEVTOOLS"), "1", StringComparison.Ordinal);
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreHostObjectsAllowed = false;
        core.Settings.IsSwipeNavigationEnabled = false;
        core.Settings.IsPinchZoomEnabled = false;
        core.Settings.AreBrowserAcceleratorKeysEnabled = false;

        core.NavigationStarting += OnNavigationStarting;
        core.NewWindowRequested += OnNewWindowRequested;
        core.ProcessFailed += OnProcessFailed;
        core.PermissionRequested += OnPermissionRequested;
        core.DownloadStarting += (_, e) => e.Cancel = true;
    }

    private void OnPermissionRequested(object? sender, CoreWebView2PermissionRequestedEventArgs e)
    {
        // 界面自身的剪贴板读取（终端粘贴）由宿主直接放行，避免弹出浏览器权限提示框。
        if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead && IsTrustedOrigin(e.Uri))
        {
            e.State = CoreWebView2PermissionState.Allow;
            e.Handled = true;
        }
    }

    private void OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(e.Uri)
            || string.Equals(e.Uri, "about:blank", StringComparison.OrdinalIgnoreCase))
            return;
        if (IsTrustedOrigin(e.Uri))
            return;

        e.Cancel = true;
        TryOpenExternal(e.Uri);
    }

    private void OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        e.Handled = true;
        TryOpenExternal(e.Uri);
    }

    private void OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        App.LogError(new InvalidOperationException($"WebView2 进程异常: {e.ProcessFailedKind} {e.Reason}"));
    }

    private static void TryOpenExternal(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
            return;
        if (!Uri.TryCreate(uri, UriKind.Absolute, out Uri? parsed))
            return;
        if (parsed.Scheme is not ("http" or "https" or "mailto"))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(parsed.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // 打开失败忽略
        }
    }

    private void ShowFailure(string title, string detail)
    {
        _lastFailure = $"{title}: {detail}";
        FailureTitle.Text = title;
        FailureDetail.Text = detail;
        FailurePanel.Visibility = Visibility.Visible;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_restoreMaximized)
        {
            _restoreMaximized = false;
            WindowState = WindowState.Maximized;
        }
        _ = InitializeAsync();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _saveStateTimer?.Stop();
        SaveWindowState();
        if (_allowClose)
            return;

        // 还有运行中的终端时，先交给前端确认；确认后通过 window.close { force: true } 再关
        if (!_closeConfirmed && _bridge?.IsReady == true)
        {
            int runningCount = CoreServices.Terminals.List().Count(s => !s.Exited);
            if (runningCount > 0)
            {
                e.Cancel = true;
                _bridge.PostEvent("window.closeRequested", new { runningCount });
                return;
            }
        }

        _allowClose = true;
        _bridge?.Dispose();
        _resources?.Dispose();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _notifier.Clicked -= OnNotificationClicked;
        _notifier.Dispose();
        _notificationSound.Dispose();
        if (_environmentHeld)
        {
            WebView2EnvironmentFactory.Release();
            _environmentHeld = false;
        }
    }

    private void OnCopyFailure(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_lastFailure ?? FailureDetail.Text);
        }
        catch
        {
            // ignore
        }
    }

    private void OnOpenLogFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.LogDirectory);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{AppPaths.LogDirectory}\"") { UseShellExecute = false });
        }
        catch
        {
            // ignore
        }
    }

    private void OnCloseFailureWindow(object sender, RoutedEventArgs e) => Close();
}
