using System.Text;

namespace SigxorWorkbench.Core;

/// <summary>原子写文件：先写同目录临时文件，再整体替换，避免写到一半留下损坏文件。</summary>
public static class AtomicFile
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

    public static void WriteAllText(string path, string content)
    {
        WriteAllBytes(path, Utf8NoBom.GetBytes(content));
    }

    public static void WriteAllBytes(string path, byte[] bytes)
    {
        string full = Path.GetFullPath(path);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string temp = full + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch
            {
                // 清理失败不影响抛出原始异常
            }
            throw;
        }
    }
}
