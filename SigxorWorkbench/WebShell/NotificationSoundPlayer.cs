using System.IO;
using System.Runtime.InteropServices;

namespace SigxorWorkbench.Host.WebShell;

/// <summary>
/// 通知提示音：运行时合成短促的 WAV（不依赖系统声音方案，也不占用外部音频文件），
/// 通过 winmm PlaySound 异步播放。attention 用急促三连音，done 用柔和的上行三音，
/// 让用户在不看屏幕时也能分辨 Claude Code 是在等待确认还是已经完成。
/// </summary>
internal sealed class NotificationSoundPlayer : IDisposable
{
    private const int SampleRate = 44100;
    private const uint SND_ASYNC = 0x0001;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    private readonly record struct Tone(double Start, double Duration, double Frequency, double Volume, double Decay = 5.0);

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(IntPtr pszSound, IntPtr hmod, uint fdwSound);

    private static readonly Tone[] AttentionTones =
    {
        // B5 - B5 - E6：短促重复 + 上行，比较抓耳
        new(0.00, 0.16, 987.77, 0.95, 4.0),
        new(0.20, 0.16, 987.77, 0.95, 4.0),
        new(0.40, 0.34, 1318.51, 1.00, 4.0),
    };

    private static readonly Tone[] DoneTones =
    {
        // E5 - G5 - C6：柔和的 C 大调上行分解和弦
        new(0.00, 0.24, 659.25, 0.55, 5.0),
        new(0.10, 0.26, 783.99, 0.60, 5.0),
        new(0.20, 0.50, 1046.50, 0.65, 4.5),
    };

    private readonly byte[] _attentionWave = BuildWave(AttentionTones);
    private readonly byte[] _doneWave = BuildWave(DoneTones);
    private GCHandle _currentHandle;
    private bool _hasCurrent;
    private bool _disposed;

    /// <summary>按通知类型播放提示音；未知 kind 按 done 处理。</summary>
    public void Play(string kind)
    {
        byte[] wave = string.Equals(kind, "attention", StringComparison.OrdinalIgnoreCase)
            ? _attentionWave
            : _doneWave;

        lock (this)
        {
            if (_disposed)
                return;

            GCHandle handle;
            try
            {
                handle = GCHandle.Alloc(wave, GCHandleType.Pinned);
            }
            catch
            {
                return;
            }

            // SND_MEMORY + SND_ASYNC 需要内存保持有效；新声音会打断旧声音，播放成功后即可释放旧的 pin。
            bool played;
            try
            {
                played = PlaySound(handle.AddrOfPinnedObject(), IntPtr.Zero, SND_MEMORY | SND_ASYNC | SND_NODEFAULT);
            }
            catch
            {
                played = false;
            }

            if (!played)
            {
                handle.Free();
                return;
            }

            if (_hasCurrent)
                _currentHandle.Free();
            _currentHandle = handle;
            _hasCurrent = true;
        }
    }

    private static byte[] BuildWave(Tone[] tones)
    {
        double totalSeconds = tones.Max(t => t.Start + t.Duration) + 0.02;
        int sampleCount = (int)Math.Ceiling(totalSeconds * SampleRate);
        var mix = new double[sampleCount];

        foreach (Tone tone in tones)
        {
            int start = (int)Math.Round(tone.Start * SampleRate);
            int length = (int)Math.Round(tone.Duration * SampleRate);
            for (int offset = 0; offset < length && start + offset < sampleCount; offset++)
            {
                double t = (double)offset / SampleRate;
                double remaining = tone.Duration - t;
                if (remaining <= 0)
                    break;

                // 短促起音 + 指数衰减 + 尾部淡出，避免爆音并让音色偏钟琴
                double attack = Math.Min(1.0, t / 0.005);
                double decay = Math.Exp(-tone.Decay * t / tone.Duration);
                double release = Math.Min(1.0, remaining / 0.012);
                double env = attack * decay * release;

                double phase = 2.0 * Math.PI * tone.Frequency * t;
                double wave = Math.Sin(phase)
                    + 0.32 * Math.Sin(phase * 2.0)
                    + 0.10 * Math.Sin(phase * 3.0);
                mix[start + offset] += wave / 1.42 * env * tone.Volume;
            }
        }

        int dataLength = sampleCount * 2;
        using var stream = new MemoryStream(44 + dataLength);
        using var writer = new BinaryWriter(stream);
        writer.Write("RIFF"u8);
        writer.Write(36 + dataLength);
        writer.Write("WAVE"u8);
        writer.Write("fmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(dataLength);
        foreach (double value in mix)
        {
            double clamped = Math.Clamp(value, -1.0, 1.0) * 0.85;
            writer.Write((short)Math.Round(clamped * short.MaxValue));
        }
        writer.Flush();
        return stream.ToArray();
    }

    public void Dispose()
    {
        lock (this)
        {
            if (_disposed)
                return;
            _disposed = true;
            try
            {
                PlaySound(IntPtr.Zero, IntPtr.Zero, 0);
            }
            catch
            {
                // 关闭阶段停止声音失败忽略
            }
            if (_hasCurrent)
            {
                _currentHandle.Free();
                _hasCurrent = false;
            }
        }
    }
}
