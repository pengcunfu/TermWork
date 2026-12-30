using System.Windows;
using System.Windows.Threading;
using Microsoft.Toolkit.Uwp.Notifications;

namespace SigxorWorkbench.Host.WebShell;

/// <summary>
/// 系统级通知：通过 Windows 原生 Toast 提醒，不驻留托盘图标，
/// 切到其他窗口时也能看到；用户点击通知时触发 <see cref="Clicked"/>。
/// </summary>
internal sealed class SystemNotifier : IDisposable
{
    private const string ActionArgument = "open";

    private readonly Dispatcher _dispatcher;
    private bool _disposed;

    /// <summary>用户点击了系统通知（在 UI 线程触发）。</summary>
    public event Action? Clicked;

    public SystemNotifier()
    {
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        ToastNotificationManagerCompat.OnActivated += OnToastActivated;
    }

    /// <summary>显示一条系统通知。</summary>
    public void Show(string kind, string title, string body)
    {
        if (_disposed)
            return;

        try
        {
            new ToastContentBuilder()
                .AddArgument("action", ActionArgument)
                .AddText(title)
                .AddText(body)
                // 提示音由 NotificationSoundPlayer 按状态播放，关闭 Toast 自带的系统提示音，避免叠音
                .AddAudio(new ToastAudio { Silent = true })
                .Show();
        }
        catch
        {
            // 通知被系统禁用或注册失败时不影响主流程
        }
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat args)
    {
        if (_disposed)
            return;

        try
        {
            ToastArguments parsed = ToastArguments.Parse(args.Argument);
            if (!parsed.TryGetValue("action", out string? action)
                || !string.Equals(action, ActionArgument, StringComparison.Ordinal))
                return;
        }
        catch
        {
            return;
        }

        // OnActivated 在后台线程触发，切回 UI 线程激活窗口
        _dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_disposed)
                Clicked?.Invoke();
        }));
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
    }
}
