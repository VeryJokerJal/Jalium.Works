using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Jalium.Works.Sdk.UI;

internal sealed class WaveBar(float level) : Bindable
{
    private double _height = Amplitude(level);
    private bool _played;
    public double Height { get => _height; private set => Set(ref _height, value); }
    public bool Played { get => _played; set => Set(ref _played, value); }
    public void SetLevel(float value) => Height = Amplitude(value);
    private static double Amplitude(float value) => 3 + Math.Round(31 * Math.Sqrt(Math.Clamp(value, 0, 1)));
}

/// <summary>Uses the platform default devices. No microphone is opened until the explicit record command.</summary>
internal sealed partial class SystemAudioDevice : IWorksAudioDevice
{
    internal static readonly SystemAudioDevice Instance = new();
    private const int FramesPerBlock = VoiceCaptureBuffer.SampleRate / 20;

    public Task RecordAsync(VoiceCaptureBuffer buffer, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        if (OperatingSystem.IsWindows()) Windows.Record(buffer, token);
        else if (OperatingSystem.IsLinux()) Linux.Record(buffer, token);
        else throw new PlatformNotSupportedException("请在此设备上提供录音服务，或导入 WAV 文件。");
    }, token);

    public Task PlayAsync(PcmWave audio, TimeSpan start, TimeSpan end, IProgress<TimeSpan> position, CancellationToken token)
    {
        var (offset, length) = audio.Bounds(start, end);
        return Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var samples = audio.Samples.Slice(offset, length);
            var interval = Stopwatch.StartNew();
            void Report(int frames)
            {
                if (interval.ElapsedMilliseconds < 60) return;
                interval.Restart();
                var current = start + TimeSpan.FromSeconds(frames / (double)audio.SampleRate);
                position.Report(current < end ? current : end);
            }
            if (OperatingSystem.IsWindows()) Windows.Play(audio.SampleRate, audio.Channels, samples.Span, Report, token);
            else if (OperatingSystem.IsLinux()) Linux.Play(audio.SampleRate, audio.Channels, samples.Span, Report, token);
            else throw new PlatformNotSupportedException("当前系统尚未提供播放设备。");
            if (!token.IsCancellationRequested) position.Report(end);
        }, token);
    }

    private static unsafe partial class Windows
    {
        private const uint DefaultDevice = uint.MaxValue;
        private const uint Done = 1;
        private const string WinMm = "winmm.dll";

        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct Format
        {
            internal ushort Encoding, Channels;
            internal uint Rate, ByteRate;
            internal ushort Alignment, Bits, Extension;

            internal Format(int rate, int channels)
            {
                Encoding = 1;
                Channels = (ushort)channels;
                Rate = (uint)rate;
                Alignment = (ushort)(channels * 2);
                ByteRate = Rate * Alignment;
                Bits = 16;
                Extension = 0;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            public byte* Data;
            public uint Length, Recorded;
            public nuint User;
            public uint Flags, Loops;
            public nint Next;
            public nuint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Position { public uint Type, Value, Padding; }

        private static void Check(uint result, string action)
        {
            if (result != 0) throw new IOException($"{action}失败，请检查系统默认声音设备、权限及占用情况（{result}）。");
        }

        internal static void Record(VoiceCaptureBuffer buffer, CancellationToken token)
        {
            const int count = 4, block = FramesPerBlock * 2;
            var bytes = new byte[count * block];
            var format = new Format(VoiceCaptureBuffer.SampleRate, 1);
            Header* queue = stackalloc Header[count];
            uint size = (uint)sizeof(Header);
            int prepared = 0, cursor = 0;
            nint device;
            Check(waveInOpen(&device, DefaultDevice, &format, 0, 0, 0), "打开麦克风");
            fixed (byte* data = bytes)
            {
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        queue[i] = new Header { Data = data + i * block, Length = block };
                        Check(waveInPrepareHeader(device, queue + i, size), "准备录音");
                        prepared++;
                        Check(waveInAddBuffer(device, queue + i, size), "提交录音缓冲");
                    }
                    Check(waveInStart(device), "开始录音");
                    long last = Environment.TickCount64;
                    while (!token.IsCancellationRequested)
                    {
                        var header = queue + cursor;
                        if ((Volatile.Read(ref header->Flags) & Done) == 0)
                        {
                            if (Environment.TickCount64 - last > 8000) throw new IOException("没有收到麦克风采样，请检查录音权限。");
                            token.WaitHandle.WaitOne(12);
                            continue;
                        }
                        if (!Append(buffer, header)) return;
                        last = Environment.TickCount64;
                        header->Recorded = 0;
                        Check(waveInAddBuffer(device, header, size), "继续录音");
                        cursor = (cursor + 1) % count;
                    }
                    // Reset returns partial as well as complete buffers. Consume them in their original queue order.
                    Check(waveInReset(device), "停止录音");
                    for (int i = 0; i < count; i++)
                        if (!Append(buffer, queue + (cursor + i) % count)) break;
                }
                finally
                {
                    waveInReset(device);
                    for (int i = 0; i < prepared; i++) waveInUnprepareHeader(device, queue + i, size);
                    waveInClose(device);
                    CryptographicOperations.ZeroMemory(bytes);
                }
            }
        }

        private static bool Append(VoiceCaptureBuffer buffer, Header* header)
        {
            if (header->Recorded > header->Length || header->Recorded % 2 != 0) throw new IOException("录音设备返回了不完整的采样。");
            return header->Recorded == 0 || buffer.Write(new ReadOnlySpan<byte>(header->Data, (int)header->Recorded));
        }

        internal static void Play(int rate, int channels, ReadOnlySpan<byte> samples, Action<int> progress, CancellationToken token)
        {
            nint device;
            var format = new Format(rate, channels);
            uint size = (uint)sizeof(Header);
            Check(waveOutOpen(&device, DefaultDevice, &format, 0, 0, 0), "打开播放设备");
            fixed (byte* data = samples)
            {
                var header = new Header { Data = data, Length = (uint)samples.Length };
                bool prepared = false;
                try
                {
                    Check(waveOutPrepareHeader(device, &header, size), "准备播放");
                    prepared = true;
                    Check(waveOutWrite(device, &header, size), "开始播放");
                    var clock = Stopwatch.StartNew();
                    double timeout = samples.Length / (double)format.ByteRate + 8;
                    while ((Volatile.Read(ref header.Flags) & Done) == 0 && !token.WaitHandle.WaitOne(20))
                    {
                        if (clock.Elapsed.TotalSeconds > timeout) throw new IOException("播放设备停止响应。");
                        var position = new Position { Type = 2 };
                        if (waveOutGetPosition(device, &position, (uint)sizeof(Position)) == 0 && position.Type == 2)
                            progress((int)position.Value);
                        else progress((int)(clock.Elapsed.TotalSeconds * rate));
                    }
                }
                finally
                {
                    waveOutReset(device);
                    if (prepared) waveOutUnprepareHeader(device, &header, size);
                    waveOutClose(device);
                }
            }
        }

        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInOpen(nint* device, uint index, Format* format, nuint callback, nuint state, uint flags);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutOpen(nint* device, uint index, Format* format, nuint callback, nuint state, uint flags);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInPrepareHeader(nint device, Header* header, uint size);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInAddBuffer(nint device, Header* header, uint size);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInUnprepareHeader(nint device, Header* header, uint size);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutPrepareHeader(nint device, Header* header, uint size);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutWrite(nint device, Header* header, uint size);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutUnprepareHeader(nint device, Header* header, uint size);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInStart(nint device);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInReset(nint device);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveInClose(nint device);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutReset(nint device);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutClose(nint device);
        [LibraryImport(WinMm), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static partial uint waveOutGetPosition(nint device, Position* position, uint size);
    }

    private static unsafe partial class Linux
    {
        private const string Alsa = "libasound.so.2";
        private const int Again = -11, Interrupted = -4;

        private static nint Open(bool recording, int rate, int channels)
        {
            const int nonBlocking = 1, signed16LittleEndian = 2, interleaved = 3;
            nint device;
            Check(snd_pcm_open(&device, "default", recording ? 1 : 0, nonBlocking));
            try
            {
                Check(snd_pcm_set_params(device, signed16LittleEndian, interleaved, (uint)channels, (uint)rate, 1, 100000));
                return device;
            }
            catch
            {
                snd_pcm_close(device);
                throw;
            }
        }

        internal static void Record(VoiceCaptureBuffer buffer, CancellationToken token)
        {
            var block = new byte[FramesPerBlock * 2];
            nint device = Open(true, VoiceCaptureBuffer.SampleRate, 1);
            try
            {
                long last = Environment.TickCount64;
                fixed (byte* data = block)
                {
                    while (!token.IsCancellationRequested)
                    {
                        nint read = snd_pcm_readi(device, data, FramesPerBlock);
                        if (!Ready(device, read, last, true)) continue;
                        if (read > FramesPerBlock) throw new IOException("录音设备返回的采样数不正确。");
                        if (!buffer.Write(block.AsSpan(0, (int)read * 2))) break;
                        last = Environment.TickCount64;
                    }
                }
            }
            finally
            {
                snd_pcm_drop(device);
                snd_pcm_close(device);
                CryptographicOperations.ZeroMemory(block);
            }
        }

        internal static void Play(int rate, int channels, ReadOnlySpan<byte> samples, Action<int> progress, CancellationToken token)
        {
            int stride = channels * 2, frames = samples.Length / stride;
            int offset = 0;
            var device = Open(false, rate, channels);
            try
            {
                long last = Environment.TickCount64;
                fixed (byte* data = samples)
                {
                    while (offset < frames && !token.IsCancellationRequested)
                    {
                        int requested = Math.Min(FramesPerBlock, frames - offset);
                        nint accepted = snd_pcm_writei(device, data + offset * stride, (nuint)requested);
                        if (!Ready(device, accepted, last, false)) continue;
                        if (accepted > requested) throw new IOException("播放设备返回的采样数不正确。");
                        last = Environment.TickCount64;
                        offset += (int)accepted;
                        nint queued;
                        progress(snd_pcm_delay(device, &queued) == 0 && queued is >= 0 && queued <= offset
                            ? offset - (int)queued : offset);
                    }
                }
                while (!token.IsCancellationRequested)
                {
                    int code = snd_pcm_drain(device);
                    if (code is not (Again or Interrupted)) { Check(code); break; }
                    if (Environment.TickCount64 - last > 8000) throw new IOException("播放设备停止响应。");
                    token.WaitHandle.WaitOne(15);
                }
            }
            finally
            {
                snd_pcm_drop(device);
                snd_pcm_close(device);
            }
        }

        private static bool Ready(nint device, nint count, long last, bool recording)
        {
            if (count > 0) return true;
            if (Environment.TickCount64 - last > 8000) throw new IOException("音频设备没有响应。");
            int code = (int)count;
            if (code == Interrupted) return false;
            if (code is 0 or Again) code = snd_pcm_wait(device, 40);
            if (code >= 0 || code is Interrupted or Again) return false;
            if (recording) throw new IOException($"录音中断，请检查设备或录音权限（{code}）。");
            Check(snd_pcm_recover(device, code, 1));
            return false;
        }

        private static void Check(int result)
        {
            if (result < 0) throw new IOException($"无法使用系统默认音频设备，请检查声音设置和权限（{result}）。");
        }

        [LibraryImport(Alsa, StringMarshalling = StringMarshalling.Utf8)]
        private static partial int snd_pcm_open(nint* device, string name, int stream, int flags);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_set_params(nint device, int format, int access, uint channels, uint rate, int resample, uint latency);
        [LibraryImport(Alsa)]
        private static partial nint snd_pcm_readi(nint device, byte* buffer, nuint count);
        [LibraryImport(Alsa)]
        private static partial nint snd_pcm_writei(nint device, byte* buffer, nuint count);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_wait(nint device, int milliseconds);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_delay(nint device, nint* frames);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_recover(nint device, int error, int silent);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_drain(nint device);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_drop(nint device);
        [LibraryImport(Alsa)]
        private static partial int snd_pcm_close(nint device);
    }
}
