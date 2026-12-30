using System.Text.Json;

namespace SigxorWorkbench.Core.Session;

/// <summary>主窗口的位置、尺寸与最大化状态。坐标为 WPF 设备无关像素（DIP）。</summary>
public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

/// <summary>窗口状态落盘到 window.json；文件缺失或损坏时返回 null，由调用方回退到默认居中。</summary>
public sealed class WindowStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    private readonly string _path;
    private readonly object _gate = new();

    public WindowStateStore(string? path = null) => _path = path ?? AppPaths.WindowStateFile;

    public WindowPlacement? Load()
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_path))
                    return null;
                WindowPlacement? placement = JsonSerializer.Deserialize<WindowPlacement>(
                    File.ReadAllText(_path), JsonOptions);
                if (placement is null)
                    return null;
                if (!double.IsFinite(placement.Left) || !double.IsFinite(placement.Top)
                    || !double.IsFinite(placement.Width) || !double.IsFinite(placement.Height)
                    || placement.Width <= 0 || placement.Height <= 0)
                    return null;
                return placement;
            }
        }
        catch
        {
            return null;
        }
    }

    public bool Save(WindowPlacement placement)
    {
        try
        {
            lock (_gate)
            {
                AtomicFile.WriteAllText(_path, JsonSerializer.Serialize(placement, JsonOptions));
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
