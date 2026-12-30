using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace SigxorWorkbench.Host.Infrastructure;

/// <summary>
/// 无边框窗口的宿主框体：去掉原生标题栏让客户区铺满窗口，同时保留边缘缩放、
/// 贴边分屏、DWM 阴影与 Windows 11 圆角；标题栏、窗口按钮与拖动区由界面自己绘制。
/// 主窗口（Vue 菜单栏）与熔岩翻译窗（WPF 标题栏）共用这一套，边框行为保持一致。
/// </summary>
internal static class FramelessWindowFrame
{
    private static readonly ConditionalWeakTable<Window, FrameHook> Hooked = new();

    private sealed record FrameHook(HwndSource Source, HwndSourceHook Hook);

    /// <summary>
    /// 句柄就绪后调用一次：去掉 WS_CAPTION，保留 WS_THICKFRAME 以支持边缘缩放、
    /// 贴边分屏与 DWM 阴影。直接改窗口样式而不是 WindowStyle，避免 WPF 重建窗口。
    /// </summary>
    public static void Apply(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        int style = GetWindowLong(hwnd, GWL_STYLE);
        int frameless = (style & ~WS_CAPTION)
            | WS_THICKFRAME
            | WS_SYSMENU
            | WS_MINIMIZEBOX
            | WS_MAXIMIZEBOX;
        if (frameless != style)
        {
            _ = SetWindowLong(hwnd, GWL_STYLE, frameless);
            _ = SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0,
                0,
                0,
                0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        }

        // 客户区铺满窗口后 DWM 不再按系统默认给窗口切圆角，显式请求 Windows 11 圆角。
        TryApplyRoundedCorners(hwnd);
        EnsureHook(window, hwnd);
    }

    /// <summary>拖动标题栏：交回系统移动循环，保证跟手、支持贴边与最大化还原。</summary>
    public static void BeginDrag(Window window)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        _ = ReleaseCapture();
        _ = SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)HTCAPTION, IntPtr.Zero);
    }

    /// <summary>
    /// 按边/角进入系统缩放循环。WebView2 的子窗口覆盖整个客户区，
    /// 顶层窗口收不到边缘的 WM_NCHITTEST，因此由界面检测到边缘后经 RPC 调用这里。
    /// </summary>
    public static void BeginResize(Window window, string edge)
    {
        if (window.WindowState != WindowState.Normal)
            return;

        int hit = edge switch
        {
            "n" => HTTOP,
            "s" => HTBOTTOM,
            "w" => HTLEFT,
            "e" => HTRIGHT,
            "nw" => HTTOPLEFT,
            "ne" => HTTOPRIGHT,
            "sw" => HTBOTTOMLEFT,
            "se" => HTBOTTOMRIGHT,
            _ => 0,
        };
        if (hit == 0)
            return;

        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return;

        _ = ReleaseCapture();
        _ = SendMessage(hwnd, WM_NCLBUTTONDOWN, (IntPtr)hit, IntPtr.Zero);
    }

    /// <summary>窗口关闭时卸载消息钩子；之后句柄销毁不再有回调。</summary>
    public static void Release(Window window)
    {
        if (!Hooked.TryGetValue(window, out FrameHook? entry))
            return;
        Hooked.Remove(window);
        try
        {
            entry.Source.RemoveHook(entry.Hook);
        }
        catch
        {
            // 旧句柄已销毁
        }
    }

    private static void EnsureHook(Window window, IntPtr hwnd)
    {
        if (Hooked.TryGetValue(window, out FrameHook? existing) && existing.Source.Handle == hwnd)
            return;

        Release(window);
        HwndSource? source = HwndSource.FromHwnd(hwnd);
        if (source is null)
            return;

        HwndSourceHook hook = (IntPtr h, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            OnMessage(window, h, msg, wParam, lParam, ref handled);
        source.AddHook(hook);
        Hooked.Add(window, new FrameHook(source, hook));
    }

    private static IntPtr OnMessage(
        Window window, IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WS_THICKFRAME 会把窗口四周约 8px 划成非客户区，自绘标题栏上方因此多出一条
        // 灰色留白。让客户区覆盖整个窗口，留白消失；边缘缩放改由 HitTestResize 负责，
        // 窗口阴影与贴边分屏不受影响。
        if (msg == WM_NCCALCSIZE)
        {
            if (wParam == IntPtr.Zero)
                return IntPtr.Zero;

            handled = true;
            return IntPtr.Zero;
        }

        // 客户区覆盖整个窗口后，边缘不再由系统当作缩放边框；自己返回缩放命中码，
        // 否则贴边拖动窗口大小时鼠标不会变成缩放光标。
        if (msg == WM_NCHITTEST)
        {
            handled = true;
            return (IntPtr)HitTestResize(window, hwnd, lParam);
        }

        if (msg != WM_GETMINMAXINFO)
            return IntPtr.Zero;

        try
        {
            IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            if (monitor == IntPtr.Zero)
                return IntPtr.Zero;

            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info))
                return IntPtr.Zero;

            // 客户区已覆盖整个窗口，最大化时直接对齐工作区，不再做边框补偿，
            // 否则标题栏会被推到屏幕外。
            // ptMaxPosition 是相对显示器原点的偏移，不是绝对屏幕坐标；
            // 显示器在主屏左侧或上方时原点为负，直接填 rcWork 会把窗口再偏出一个显示器宽度。
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            mmi.ptMaxPosition.X = info.rcWork.Left - info.rcMonitor.Left;
            mmi.ptMaxPosition.Y = info.rcWork.Top - info.rcMonitor.Top;
            mmi.ptMaxSize.X = info.rcWork.Right - info.rcWork.Left;
            mmi.ptMaxSize.Y = info.rcWork.Bottom - info.rcWork.Top;
            Marshal.StructureToPtr(mmi, lParam, false);
            handled = true;
        }
        catch
        {
            // 取不到监视器信息时保持系统默认最大化
        }

        return IntPtr.Zero;
    }

    /// <summary>屏幕坐标落在窗口四边缩放带内时返回对应 HT 命中码，其余交给客户区。</summary>
    private static int HitTestResize(Window window, IntPtr hwnd, IntPtr lParam)
    {
        if (window.WindowState != WindowState.Normal)
            return HTCLIENT;

        long packed = lParam.ToInt64();
        int x = unchecked((short)(packed & 0xFFFF));
        int y = unchecked((short)((packed >> 16) & 0xFFFF));
        if (!GetWindowRect(hwnd, out RECT rect))
            return HTCLIENT;

        uint dpi = GetDpiForWindow(hwnd);
        int borderX = GetSystemMetricsForDpi(SM_CXSIZEFRAME, dpi)
            + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        int borderY = GetSystemMetricsForDpi(SM_CYSIZEFRAME, dpi)
            + GetSystemMetricsForDpi(SM_CXPADDEDBORDER, dpi);
        bool left = x < rect.Left + borderX;
        bool right = x >= rect.Right - borderX;
        bool top = y < rect.Top + borderY;
        bool bottom = y >= rect.Bottom - borderY;

        return (top, bottom, left, right) switch
        {
            (true, _, true, _) => HTTOPLEFT,
            (true, _, _, true) => HTTOPRIGHT,
            (_, true, true, _) => HTBOTTOMLEFT,
            (_, true, _, true) => HTBOTTOMRIGHT,
            (true, _, _, _) => HTTOP,
            (_, true, _, _) => HTBOTTOM,
            (_, _, true, _) => HTLEFT,
            (_, _, _, true) => HTRIGHT,
            _ => HTCLIENT,
        };
    }

    /// <summary>Windows 11 上为无边框窗口恢复 DWM 圆角；旧系统不支持时静默跳过。</summary>
    private static void TryApplyRoundedCorners(IntPtr hwnd)
    {
        int preference = DWMWCP_ROUND;
        try
        {
            _ = DwmSetWindowAttribute(
                hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref preference, sizeof(int));
        }
        catch (DllNotFoundException)
        {
            // Windows 10 之前没有 dwmapi 入口
        }
        catch (EntryPointNotFoundException)
        {
            // Windows 11 之前没有圆角属性
        }
    }

    private const int GWL_STYLE = -16;
    private const int WS_CAPTION = 0x00C00000;
    private const int WS_THICKFRAME = 0x00040000;
    private const int WS_SYSMENU = 0x00080000;
    private const int WS_MINIMIZEBOX = 0x00020000;
    private const int WS_MAXIMIZEBOX = 0x00010000;
    private const int SWP_NOSIZE = 0x0001;
    private const int SWP_NOMOVE = 0x0002;
    private const int SWP_NOZORDER = 0x0004;
    private const int SWP_NOACTIVATE = 0x0010;
    private const int SWP_FRAMECHANGED = 0x0020;
    private const int WM_NCLBUTTONDOWN = 0x00A1;
    private const int WM_NCCALCSIZE = 0x0083;
    private const int WM_NCHITTEST = 0x0084;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int HTCAPTION = 2;
    private const int HTCLIENT = 1;
    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int SM_CXSIZEFRAME = 32;
    private const int SM_CYSIZEFRAME = 33;
    private const int SM_CXPADDEDBORDER = 92;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_ROUND = 2;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public POINT ptReserved;
        public POINT ptMaxSize;
        public POINT ptMaxPosition;
        public POINT ptMinTrackSize;
        public POINT ptMaxTrackSize;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int nIndex, uint dpi);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
