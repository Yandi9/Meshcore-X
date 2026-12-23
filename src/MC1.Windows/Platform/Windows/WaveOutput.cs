using System.Runtime.InteropServices;
using MC1.Windows.Services;

namespace MC1.Windows.Platform.Windows;

/// <summary>Streams generated sound to Windows' default output (waveOut): it starts at once and needs no file.</summary>
internal sealed class WaveOutput : IAudioOutput
{
    public IPlayingSound Play(int sampleRate, int channels, Func<float[], int> render, int bufferMs) => new Sound(sampleRate, channels, render, bufferMs);

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SamplesPerSecond, BytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WaveHeader
    {
        public IntPtr Data;
        public uint BufferLength, BytesRecorded;
        public IntPtr User;
        public uint Flags, Loops;
        public IntPtr Next, Reserved;
    }

    private const uint CallbackEvent = 0x00050000, HeaderDone = 1;
    private static readonly uint HeaderSize = (uint)Marshal.SizeOf<WaveHeader>();

    [DllImport("winmm.dll")] private static extern uint waveOutOpen(out IntPtr handle, uint device, in WaveFormat format, IntPtr callback, IntPtr instance, uint flags);
    [DllImport("winmm.dll")] private static extern uint waveOutPrepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutUnprepareHeader(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutWrite(IntPtr handle, IntPtr header, uint size);
    [DllImport("winmm.dll")] private static extern uint waveOutReset(IntPtr handle);
    [DllImport("winmm.dll")] private static extern uint waveOutClose(IntPtr handle);

    private sealed class Sound : IPlayingSound
    {
        private const int BufferCount = 4;
        private readonly int _rate, _channels, _frames;
        private readonly Func<float[], int> _render;
        private readonly IntPtr _handle;
        private readonly AutoResetEvent _done = new(false);
        private readonly IntPtr[] _headers = new IntPtr[BufferCount];
        private readonly IntPtr[] _data = new IntPtr[BufferCount];
        private readonly int[] _lengths = new int[BufferCount];
        private volatile bool _stop;
        private long _played;
        private long _lastDone = Environment.TickCount64;
        private volatile bool _finished;

        public Sound(int rate, int channels, Func<float[], int> render, int bufferMs)
        {
            (_rate, _channels, _render) = (rate, channels, render);
            _frames = rate * bufferMs / 1000;
            var format = new WaveFormat
            {
                FormatTag = 1, Channels = (ushort)channels, SamplesPerSecond = (uint)rate, BitsPerSample = 16,
                BlockAlign = (ushort)(channels * 2), BytesPerSecond = (uint)(rate * channels * 2),
            };
            var error = waveOutOpen(out _handle, uint.MaxValue, format, _done.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (error != 0) throw new InvalidOperationException(L.T("No sound output on this PC."));
            for (var i = 0; i < BufferCount; i++)
            {
                _data[i] = Marshal.AllocHGlobal(_frames * channels * 2);
                _headers[i] = Marshal.AllocHGlobal((int)HeaderSize);
                Marshal.StructureToPtr(new WaveHeader { Data = _data[i], BufferLength = (uint)(_frames * channels * 2), Flags = 0 }, _headers[i], false);
                waveOutPrepareHeader(_handle, _headers[i], HeaderSize);
            }
            new Thread(Run) { IsBackground = true, Name = "Sound", Priority = ThreadPriority.AboveNormal }.Start();
        }

        /// <summary>Whole buffers played, plus the time since (the driver reports only finished ones).</summary>
        public double Position => (Interlocked.Read(ref _played) / (double)_rate) + Math.Min(_frames / (double)_rate, (Environment.TickCount64 - Interlocked.Read(ref _lastDone)) / 1000.0);
        public bool IsFinished => _finished;

        private bool Fill(int i, float[] samples, short[] pcm)
        {
            var count = _render(samples);
            if (count <= 0) return false;
            for (var k = 0; k < count; k++) pcm[k] = (short)(Math.Clamp(samples[k], -1f, 1f) * short.MaxValue);
            Array.Clear(pcm, count, pcm.Length - count);
            Marshal.Copy(pcm, 0, _data[i], pcm.Length);
            _lengths[i] = count / _channels;
            return waveOutWrite(_handle, _headers[i], HeaderSize) == 0;
        }

        private void Run()
        {
            try
            {
                var samples = new float[_frames * _channels];
                var pcm = new short[samples.Length];
                var queued = new Queue<int>();
                var more = true;
                for (var i = 0; i < BufferCount && more; i++)
                    if (more = Fill(i, samples, pcm)) queued.Enqueue(i);
                while (queued.Count > 0 && !_stop)
                {
                    _done.WaitOne(500);
                    while (queued.TryPeek(out var i) && !_stop && (Marshal.PtrToStructure<WaveHeader>(_headers[i]).Flags & HeaderDone) != 0)
                    {
                        queued.Dequeue();
                        Interlocked.Add(ref _played, _lengths[i]);
                        Interlocked.Exchange(ref _lastDone, Environment.TickCount64);
                        if (more && (more = Fill(i, samples, pcm))) queued.Enqueue(i);
                    }
                }
            }
            catch { /* the sound ends; nothing else depends on it */ }
            finally
            {
                waveOutReset(_handle);
                for (var i = 0; i < BufferCount; i++)
                {
                    waveOutUnprepareHeader(_handle, _headers[i], HeaderSize);
                    Marshal.FreeHGlobal(_headers[i]);
                    Marshal.FreeHGlobal(_data[i]);
                }
                waveOutClose(_handle);
                _done.Dispose();
                _finished = true;
            }
        }

        public void Dispose() => _stop = true;
    }
}
