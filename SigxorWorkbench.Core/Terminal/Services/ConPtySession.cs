using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using SigxorWorkbench.Core.Terminal.Models;
using SigxorWorkbench.Core.Terminal.Native;

namespace SigxorWorkbench.Core.Terminal.Services;

/// <summary>固定容量的字节环形缓冲，保留终端最近一段输出用于重新挂载回放。</summary>
internal sealed class RingBuffer
{
    private readonly byte[] _buffer;
    private int _start;
    private int _length;

    public RingBuffer(int capacity) => _buffer = new byte[capacity];

    public void Append(byte[] data, int offset, int count)
    {
        if (count <= 0)
            return;
        if (count >= _buffer.Length)
        {
            Buffer.BlockCopy(data, offset + count - _buffer.Length, _buffer, 0, _buffer.Length);
            _start = 0;
            _length = _buffer.Length;
            return;
        }
        if (_length + count > _buffer.Length)
        {
            int overflow = _length + count - _buffer.Length;
            _start = (_start + overflow) % _buffer.Length;
            _length -= overflow;
        }
        int end = (_start + _length) % _buffer.Length;
        int first = Math.Min(count, _buffer.Length - end);
        Buffer.BlockCopy(data, offset, _buffer, end, first);
        if (first < count)
            Buffer.BlockCopy(data, offset + first, _buffer, 0, count - first);
        _length += count;
    }

    public byte[] Snapshot()
    {
        var result = new byte[_length];
        int first = Math.Min(_length, _buffer.Length - _start);
        Buffer.BlockCopy(_buffer, _start, result, 0, first);
        if (first < _length)
            Buffer.BlockCopy(_buffer, 0, result, first, _length - first);
        return result;
    }
}

/// <summary>
/// 一个 ConPTY 终端会话：伪控制台 + 子进程（加入 Job Object 保证进程树回收）+ 输入输出管道。
/// 输出由专用线程阻塞读取，攒批后通过 OnData 回调推送（约 12ms 或 32KB 一批）。
/// </summary>
internal sealed class ConPtySession : IDisposable
{
    private const int RingCapacity = 256 * 1024;
    private const int HighWaterBytes = 4 * 1024 * 1024;
    private const int BatchBytes = 32 * 1024;

    private readonly Action<byte[]> _onData;
    private readonly Action<int> _onExit;

    private IntPtr _hPC;
    private IntPtr _inputWrite;
    private IntPtr _outputRead;
    private IntPtr _hProcess;
    private IntPtr _hJob;

    private readonly object _pcLock = new();
    private readonly object _writeLock = new();
    private readonly object _outLock = new();
    private readonly RingBuffer _ring = new(RingCapacity);
    private readonly MemoryStream _pending = new();
    private int _pendingBytes;
    private readonly AutoResetEvent _flushSignal = new(false);
    private readonly ManualResetEventSlim _readerDone = new(false);
    private int _disposed;
    private int _pseudoConsoleClosed;
    private int _exited;

    public string SessionId { get; }
    public int ProcessId { get; }
    public bool Exited => Volatile.Read(ref _exited) != 0;
    public int? ExitCode { get; private set; }

    private ConPtySession(
        string sessionId, int processId,
        IntPtr hPC, IntPtr inputWrite, IntPtr outputRead, IntPtr hProcess, IntPtr hJob,
        Action<byte[]> onData, Action<int> onExit)
    {
        SessionId = sessionId;
        ProcessId = processId;
        _hPC = hPC;
        _inputWrite = inputWrite;
        _outputRead = outputRead;
        _hProcess = hProcess;
        _hJob = hJob;
        _onData = onData;
        _onExit = onExit;

        StartThread(ReadLoop, "sigxorworkbench-pty-read");
        StartThread(FlushLoop, "sigxorworkbench-pty-flush");
        StartThread(ExitLoop, "sigxorworkbench-pty-exit");
    }

    public static ConPtySession Start(
        string sessionId,
        ShellDefinition shell,
        string workingDirectory,
        short cols,
        short rows,
        Action<byte[]> onData,
        Action<int> onExit,
        string? historyFile = null)
    {
        if (!Directory.Exists(workingDirectory))
            throw new InvalidOperationException("工作目录不存在：" + workingDirectory);

        cols = (short)Math.Clamp((int)cols, 2, 500);
        rows = (short)Math.Clamp((int)rows, 1, 300);

        IntPtr inputRead = IntPtr.Zero, inputWrite = IntPtr.Zero;
        IntPtr outputRead = IntPtr.Zero, outputWrite = IntPtr.Zero;
        IntPtr hPC = IntPtr.Zero, attrList = IntPtr.Zero, envBlock = IntPtr.Zero, job = IntPtr.Zero;
        ConPtyNative.PROCESS_INFORMATION pi = default;

        try
        {
            var sa = new ConPtyNative.SECURITY_ATTRIBUTES
            {
                nLength = Marshal.SizeOf<ConPtyNative.SECURITY_ATTRIBUTES>(),
                bInheritHandle = true,
            };
            if (!ConPtyNative.CreatePipe(out inputRead, out inputWrite, ref sa, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe(input) 失败");
            if (!ConPtyNative.CreatePipe(out outputRead, out outputWrite, ref sa, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreatePipe(output) 失败");

            int hr = ConPtyNative.CreatePseudoConsole(new ConPtyNative.COORD(cols, rows), inputRead, outputWrite, 0, out hPC);
            if (hr != 0)
                throw new InvalidOperationException($"CreatePseudoConsole 失败 (0x{hr:X8})");

            // 属性列表：把伪控制台句柄传给子进程
            IntPtr attrSize = IntPtr.Zero;
            ConPtyNative.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            attrList = Marshal.AllocHGlobal(attrSize);
            if (!ConPtyNative.InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "InitializeProcThreadAttributeList 失败");
            if (!ConPtyNative.UpdateProcThreadAttribute(
                    attrList, 0, (IntPtr)ConPtyNative.PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "UpdateProcThreadAttribute 失败");

            // 作业对象：关闭句柄或应用退出时杀掉整棵进程树
            job = ConPtyNative.CreateJobObjectW(IntPtr.Zero, null);
            if (job != IntPtr.Zero)
            {
                var limits = new ConPtyNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                limits.BasicLimitInformation.LimitFlags = ConPtyNative.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                int len = Marshal.SizeOf<ConPtyNative.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                IntPtr ptr = Marshal.AllocHGlobal(len);
                try
                {
                    Marshal.StructureToPtr(limits, ptr, false);
                    ConPtyNative.SetInformationJobObject(job, ConPtyNative.JobObjectExtendedLimitInformation, ptr, (uint)len);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
            }

            var overrides = new Dictionary<string, string?>
            {
                ["TERM"] = "xterm-256color",
                ["COLORTERM"] = "truecolor",
                ["SIGXORWORKBENCH"] = "1",
                // 供 Claude Code hooks 把状态事件写回对应终端会话
                [ClaudeHookSetup.SessionIdEnv] = sessionId,
            };
            if (shell.UnixLike)
                overrides["CHERE_INVOKING"] = "1";
            TerminalHistory.ApplyEnvironment(overrides, shell, historyFile);
            envBlock = ConPtyNative.BuildEnvironmentBlock(overrides);

            var commandLine = new StringBuilder();
            commandLine.Append('"').Append(shell.Executable).Append('"');
            string shellArguments = TerminalHistory.BuildArguments(shell, historyFile);
            if (!string.IsNullOrWhiteSpace(shellArguments))
                commandLine.Append(' ').Append(shellArguments);

            // STARTF_USESTDHANDLES + 空句柄是必须的：否则子进程不会正确挂到伪控制台上
            var startup = new ConPtyNative.STARTUPINFOEX();
            startup.StartupInfo.cb = Marshal.SizeOf<ConPtyNative.STARTUPINFOEX>();
            startup.StartupInfo.dwFlags |= (int)ConPtyNative.STARTF_USESTDHANDLES;
            startup.StartupInfo.hStdInput = IntPtr.Zero;
            startup.StartupInfo.hStdOutput = IntPtr.Zero;
            startup.StartupInfo.hStdError = IntPtr.Zero;
            startup.lpAttributeList = attrList;

            uint flags = ConPtyNative.EXTENDED_STARTUPINFO_PRESENT
                | ConPtyNative.CREATE_UNICODE_ENVIRONMENT
                | ConPtyNative.CREATE_SUSPENDED;
            int siSize = Marshal.SizeOf<ConPtyNative.STARTUPINFOEX>();
            IntPtr siPtr = Marshal.AllocHGlobal(siSize);
            try
            {
                Marshal.StructureToPtr(startup, siPtr, false);
                if (!ConPtyNative.CreateProcessW(
                        null, commandLine, IntPtr.Zero, IntPtr.Zero, false, flags, envBlock,
                        workingDirectory, siPtr, out pi))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "启动终端进程失败");
            }
            finally
            {
                Marshal.DestroyStructure<ConPtyNative.STARTUPINFOEX>(siPtr);
                Marshal.FreeHGlobal(siPtr);
            }

            if (job != IntPtr.Zero)
                ConPtyNative.AssignProcessToJobObject(job, pi.hProcess);

            ConPtyNative.ResumeThread(pi.hThread);
            CloseHandleQuietly(pi.hThread);
            pi.hThread = IntPtr.Zero;

            // 子进程已挂接，父进程不再需要伪控制台那一端的管道句柄
            CloseHandleQuietly(inputRead);
            inputRead = IntPtr.Zero;
            CloseHandleQuietly(outputWrite);
            outputWrite = IntPtr.Zero;

            var session = new ConPtySession(
                sessionId, pi.dwProcessId, hPC, inputWrite, outputRead, pi.hProcess, job, onData, onExit);

            // 所有权已交给 session
            hPC = IntPtr.Zero;
            inputWrite = IntPtr.Zero;
            outputRead = IntPtr.Zero;
            pi.hProcess = IntPtr.Zero;
            job = IntPtr.Zero;
            return session;
        }
        catch
        {
            CloseHandleQuietly(inputRead);
            CloseHandleQuietly(inputWrite);
            CloseHandleQuietly(outputRead);
            CloseHandleQuietly(outputWrite);
            CloseHandleQuietly(pi.hThread);
            CloseHandleQuietly(pi.hProcess);
            if (job != IntPtr.Zero)
            {
                ConPtyNative.TerminateJobObject(job, 1);
                CloseHandleQuietly(job);
            }
            if (hPC != IntPtr.Zero)
            {
                try { ConPtyNative.ClosePseudoConsole(hPC); } catch { }
            }
            throw;
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                try { ConPtyNative.DeleteProcThreadAttributeList(attrList); } catch { }
                Marshal.FreeHGlobal(attrList);
            }
            if (envBlock != IntPtr.Zero)
                Marshal.FreeHGlobal(envBlock);
        }
    }

    public void Write(byte[] data)
    {
        if (data.Length == 0 || Volatile.Read(ref _disposed) != 0)
            return;
        lock (_writeLock)
        {
            if (_inputWrite == IntPtr.Zero)
                return;
            int offset = 0;
            while (offset < data.Length)
            {
                byte[] slice = offset == 0 ? data : data[offset..];
                if (!ConPtyNative.WriteFile(_inputWrite, slice, (uint)slice.Length, out uint written, IntPtr.Zero) || written == 0)
                    break;
                offset += (int)written;
            }
        }
    }

    public void Resize(short cols, short rows)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        cols = (short)Math.Clamp((int)cols, 2, 500);
        rows = (short)Math.Clamp((int)rows, 1, 300);
        lock (_pcLock)
        {
            if (_hPC != IntPtr.Zero)
                ConPtyNative.ResizePseudoConsole(_hPC, new ConPtyNative.COORD(cols, rows));
        }
    }

    public byte[] GetBufferedOutput()
    {
        lock (_outLock)
            return _ring.Snapshot();
    }

    /// <summary>
    /// 作业对象中除根 shell 之外是否还有存活进程。
    /// shell 空闲时作业里只有根进程；执行命令时其子进程（及后代）会继承作业成员身份。
    /// </summary>
    public bool HasActiveProcess()
    {
        if (Exited || Volatile.Read(ref _disposed) != 0)
            return false;
        IntPtr job = _hJob;
        if (job == IntPtr.Zero)
            return false;

        const int capacity = 64;
        int size = 8 + IntPtr.Size * capacity;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!ConPtyNative.QueryInformationJobObject(
                    job, ConPtyNative.JobObjectBasicProcessIdList, buffer, (uint)size, out _))
            {
                // 列表超过缓冲容量时仍会回填进程总数，可据此判断
                if (Marshal.GetLastWin32Error() is not (ConPtyNative.ErrorInsufficientBuffer or ConPtyNative.ErrorMoreData))
                    return false;
            }
            int assigned = Marshal.ReadInt32(buffer);
            return assigned > 1;
        }
        catch
        {
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>作业对象中当前存活的全部进程 ID（含根 shell 及其后代）；已退出或不可用时返回空。</summary>
    public int[] GetProcessIds()
    {
        if (Exited || Volatile.Read(ref _disposed) != 0)
            return [];
        IntPtr job = _hJob;
        if (job == IntPtr.Zero)
            return [];

        int capacity = 64;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            int size = 8 + IntPtr.Size * capacity;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (ConPtyNative.QueryInformationJobObject(
                        job, ConPtyNative.JobObjectBasicProcessIdList, buffer, (uint)size, out _))
                {
                    int count = Math.Min(Marshal.ReadInt32(buffer, 4), capacity);
                    var pids = new int[count];
                    for (int i = 0; i < count; i++)
                        pids[i] = (int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size).ToInt64();
                    return pids;
                }
                int err = Marshal.GetLastWin32Error();
                if (err is ConPtyNative.ErrorInsufficientBuffer or ConPtyNative.ErrorMoreData)
                {
                    int assigned = Marshal.ReadInt32(buffer);
                    if (assigned > capacity && assigned < 16 * 1024)
                    {
                        capacity = assigned + 16;
                        continue;
                    }
                }
                return [];
            }
            catch
            {
                return [];
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return [];
    }

    private void ReadLoop()
    {
        var buffer = new byte[32768];
        try
        {
            while (true)
            {
                if (!ConPtyNative.ReadFile(_outputRead, buffer, (uint)buffer.Length, out uint read, IntPtr.Zero) || read == 0)
                    break;
                lock (_outLock)
                {
                    _ring.Append(buffer, 0, (int)read);
                    _pending.Write(buffer, 0, (int)read);
                    _pendingBytes += (int)read;
                }
                _flushSignal.Set();
                while (Volatile.Read(ref _pendingBytes) > HighWaterBytes)
                    Thread.Sleep(5);
            }
        }
        catch
        {
            // 管道关闭或进程退出
        }
        finally
        {
            _readerDone.Set();
            FlushNow();
        }
    }

    private void FlushLoop()
    {
        try
        {
            while (Volatile.Read(ref _disposed) == 0)
            {
                _flushSignal.WaitOne(60);
                int pending = Volatile.Read(ref _pendingBytes);
                if (pending == 0)
                    continue;
                if (pending < BatchBytes)
                    Thread.Sleep(12);
                FlushNow();
            }
        }
        catch
        {
            // 退出过程中忽略
        }
        finally
        {
            FlushNow();
        }
    }

    private void FlushNow()
    {
        byte[]? data = null;
        lock (_outLock)
        {
            if (_pendingBytes > 0)
            {
                data = _pending.ToArray();
                _pending.SetLength(0);
                _pendingBytes = 0;
            }
        }
        if (data is { Length: > 0 })
        {
            try
            {
                _onData(data);
            }
            catch
            {
                // 回调异常不能拖垮读取线程
            }
        }
    }

    private void ExitLoop()
    {
        try
        {
            ConPtyNative.WaitForSingleObject(_hProcess, ConPtyNative.INFINITE);
            ConPtyNative.GetExitCodeProcess(_hProcess, out uint code);
            ExitCode = unchecked((int)code);
            Interlocked.Exchange(ref _exited, 1);

            if (Volatile.Read(ref _disposed) == 0)
            {
                try { _onExit(ExitCode.Value); } catch { }
            }

            // 给输出管道一点时间排空，然后关闭伪控制台让读取线程收到 EOF
            Thread.Sleep(150);
            ClosePseudoConsoleOnce();
        }
        catch
        {
            // ignore
        }
    }

    private void ClosePseudoConsoleOnce()
    {
        if (Interlocked.Exchange(ref _pseudoConsoleClosed, 1) != 0)
            return;
        lock (_pcLock)
        {
            if (_hPC != IntPtr.Zero)
            {
                IntPtr pc = _hPC;
                _hPC = IntPtr.Zero;
                try { ConPtyNative.ClosePseudoConsole(pc); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        try
        {
            if (_hJob != IntPtr.Zero)
                ConPtyNative.TerminateJobObject(_hJob, 1);
        }
        catch
        {
            // ignore
        }

        ClosePseudoConsoleOnce();

        lock (_writeLock)
        {
            CloseHandleQuietly(_inputWrite);
            _inputWrite = IntPtr.Zero;
        }

        _readerDone.Wait(1000);
        CloseHandleQuietly(_outputRead);
        _outputRead = IntPtr.Zero;

        CloseHandleQuietly(_hProcess);
        _hProcess = IntPtr.Zero;
        CloseHandleQuietly(_hJob);
        _hJob = IntPtr.Zero;

        _flushSignal.Set();
        FlushNow();
        _flushSignal.Dispose();
    }

    private static void CloseHandleQuietly(IntPtr handle)
    {
        if (handle == IntPtr.Zero)
            return;
        try { ConPtyNative.CloseHandle(handle); } catch { }
    }

    private static void StartThread(Action action, string name)
    {
        var thread = new Thread(() => action())
        {
            IsBackground = true,
            Name = name,
        };
        thread.Start();
    }
}
