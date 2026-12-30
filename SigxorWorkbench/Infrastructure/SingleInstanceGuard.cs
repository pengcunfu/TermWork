using System.Threading;

namespace SigxorWorkbench.Host.Infrastructure;

/// <summary>
/// 发布版单实例守卫：同一 Windows 会话内只允许一个发布版实例。
/// 开发版（Debug 构建或设置了 SIGXORWORKBENCH_WEBUI_URL）不经过此守卫，允许多开。
/// 命名互斥体由系统维护，进程退出（含异常崩溃）后自动释放，不会残留锁。
/// </summary>
internal sealed class SingleInstanceGuard : IDisposable
{
    private const string MutexName = @"Local\SigxorWorkbench.SingleInstance";

    private Mutex? _mutex;

    private SingleInstanceGuard(Mutex mutex) => _mutex = mutex;

    /// <summary>尝试取得单实例锁；已有发布版实例在运行时返回 false。</summary>
    public static bool TryAcquire(out SingleInstanceGuard? guard)
    {
        guard = null;
        Mutex mutex;
        bool createdNew;
        try
        {
            mutex = new Mutex(initiallyOwned: true, MutexName, out createdNew);
        }
        catch (Exception)
        {
            // 无法创建互斥体时放行启动，避免单实例检查本身导致程序打不开。
            return true;
        }

        if (!createdNew)
        {
            mutex.Dispose();
            return false;
        }
        guard = new SingleInstanceGuard(mutex);
        return true;
    }

    public void Dispose()
    {
        Mutex? mutex = Interlocked.Exchange(ref _mutex, null);
        if (mutex is null)
            return;
        try { mutex.ReleaseMutex(); } catch { }
        try { mutex.Dispose(); } catch { }
    }
}
