using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;

namespace SigxorWorkbench.Host.Infrastructure;

/// <summary>
/// 「在燧岚工作台打开」的实例间转发通道。
/// 右键菜单再次启动 <c>SigxorWorkbench.exe --open</c> 时，如果已有实例占用同一用户数据目录
/// （同一 WebView2 用户数据目录不能同时被两个进程初始化），就把目录经命名管道交给
/// 已运行的实例打开，然后立即退出。管道名由用户数据目录派生，不同 SIGXORWORKBENCH_DATA_DIR 互不干扰。
/// </summary>
internal static class OpenRequestPipe
{
    public const int ConnectTimeoutMs = 800;
    public const int AckTimeoutMs = 3000;

    /// <summary>只激活已运行窗口、不打开目录的控制消息（发布版再次启动时使用）。</summary>
    public const string ActivateMessage = "--activate";

    public static string PipeName { get; } = BuildPipeName();

    public static bool IsActivateRequest(string message) =>
        string.Equals(message, ActivateMessage, StringComparison.Ordinal);

    private static string BuildPipeName()
    {
        string dataDir = Path.GetFullPath(SigxorWorkbench.Core.AppPaths.UserDataDirectory)
            .TrimEnd('\\', '/')
            .ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(dataDir));
        return "SigxorWorkbench.Open." + Convert.ToHexString(hash, 0, 8);
    }

    /// <summary>尝试把打开请求发送给已运行的实例；没有实例接收时返回 false。</summary>
    public static bool TrySend(string path) => TrySendMessage(path);

    /// <summary>尝试唤醒已运行实例的窗口到前台；没有实例接收时返回 false。</summary>
    public static bool TryActivate() => TrySendMessage(ActivateMessage);

    private static bool TrySendMessage(string message)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
            try
            {
                client.Connect(ConnectTimeoutMs);
            }
            catch (TimeoutException)
            {
                return false;
            }
            catch (IOException)
            {
                return false;
            }

            byte[] payload = Encoding.UTF8.GetBytes(message + "\n");
            client.Write(payload, 0, payload.Length);
            client.Flush();

            byte[] buffer = new byte[64];
            Task<int> read = client.ReadAsync(buffer, 0, buffer.Length);
            if (!read.Wait(AckTimeoutMs))
                return false;
            int count = read.Result;
            return count > 0
                && Encoding.UTF8.GetString(buffer, 0, count).StartsWith("OK", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>已运行实例上的命名管道服务端：把收到的目录交给回调（通常是主窗口）。</summary>
internal sealed class OpenRequestServer : IDisposable
{
    private readonly string _pipeName;
    private readonly Action<string> _handler;
    private readonly CancellationTokenSource _cts = new();
    private NamedPipeServerStream? _pipe;
    private Task? _loop;

    public OpenRequestServer(string pipeName, Action<string> handler)
    {
        _pipeName = pipeName;
        _handler = handler;
    }

    public void Start()
    {
        try
        {
            _pipe = new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                maxNumberOfServerInstances: 1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (IOException)
        {
            // 已有实例占用同名管道：本实例不提供转发，只正常运行。
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }
        _loop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        NamedPipeServerStream? pipe = _pipe;
        while (pipe is not null && !token.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (IOException)
            {
                continue;
            }

            try
            {
                using (var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true))
                {
                    string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(line))
                        _handler(line.Trim());
                }
                byte[] ack = Encoding.UTF8.GetBytes("OK\n");
                await pipe.WriteAsync(ack, token).ConfigureAwait(false);
                await pipe.FlushAsync(token).ConfigureAwait(false);
            }
            catch
            {
                // 客户端中途断开或应用退出：忽略，继续等待下一个请求。
            }
            finally
            {
                try { pipe.Disconnect(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        try { _loop?.Wait(500); } catch { }
        try { _cts.Dispose(); } catch { }
    }
}
