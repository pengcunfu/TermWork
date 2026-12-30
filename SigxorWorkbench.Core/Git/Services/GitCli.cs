using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using SigxorWorkbench.Core.Git.Models;

namespace SigxorWorkbench.Core.Git.Services;

/// <summary>
/// 调用本机 git.exe 的统一入口：同一仓库串行执行、禁用交互提示、UTF-8 捕获原始字节、超时强杀进程树。
/// </summary>
public static class GitCli
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.OrdinalIgnoreCase);

    public static async Task<GitCliResult> RunAsync(
        string root, IReadOnlyList<string> args, string? stdin = null, int timeoutMs = 20000)
    {
        string key = Path.GetFullPath(root);
        SemaphoreSlim gate = Gates.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        // 等待同仓库其他 git 命令也计入超时，避免慢命令（大仓库 status、推送）导致调用无限排队堆积
        var waitWatch = Stopwatch.StartNew();
        if (!await gate.WaitAsync(timeoutMs).ConfigureAwait(false))
            return new GitCliResult { ExitCode = -1, TimedOut = true, StdErr = "git 执行超时" };
        int remainingMs = Math.Max(1000, timeoutMs - (int)waitWatch.ElapsedMilliseconds);
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "git",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                WorkingDirectory = Directory.Exists(key) ? key : Environment.CurrentDirectory,
            };
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(key);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("core.quotepath=false");
            foreach (string arg in args)
                psi.ArgumentList.Add(arg);
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            psi.Environment["GIT_PAGER"] = "cat";
            // 防止 merge/rebase/cherry-pick --continue 等命令等待交互式编辑器
            psi.Environment["GIT_EDITOR"] = "true";
            psi.Environment["GIT_SEQUENCE_EDITOR"] = "true";
            psi.Environment["GIT_MERGE_AUTOEDIT"] = "no";

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
                throw new InvalidOperationException("无法启动 git，请确认已安装 Git 并在 PATH 中");

            Task<byte[]> outTask = ReadAllBytesAsync(process.StandardOutput.BaseStream);
            Task<byte[]> errTask = ReadAllBytesAsync(process.StandardError.BaseStream);

            try
            {
                if (stdin is not null)
                {
                    byte[] input = Encoding.UTF8.GetBytes(stdin);
                    await process.StandardInput.BaseStream.WriteAsync(input).ConfigureAwait(false);
                    await process.StandardInput.BaseStream.FlushAsync().ConfigureAwait(false);
                }
                process.StandardInput.Close();
            }
            catch
            {
                // 进程提前退出时 stdin 写入失败可以忽略，退出码与 stderr 仍能说明原因
            }

            bool exited = false;
            using (var cts = new CancellationTokenSource(remainingMs))
            {
                try
                {
                    await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    exited = true;
                }
                catch (OperationCanceledException)
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                }
            }

            byte[] outBytes;
            byte[] errBytes;
            try
            {
                outBytes = await outTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                errBytes = await errTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            }
            catch
            {
                outBytes = [];
                errBytes = [];
            }

            return new GitCliResult
            {
                ExitCode = exited ? process.ExitCode : -1,
                TimedOut = !exited,
                StdOut = Encoding.UTF8.GetString(outBytes),
                StdErr = Encoding.UTF8.GetString(errBytes),
                StdOutBytes = outBytes,
            };
        }
        catch (Exception ex)
        {
            return new GitCliResult { ExitCode = -1, StdErr = ex.Message };
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream)
    {
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory).ConfigureAwait(false);
        return memory.ToArray();
    }
}
