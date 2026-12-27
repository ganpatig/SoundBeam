using System.Diagnostics;
using System.Runtime.InteropServices;
using SoundBeam.Speakers.Streaming;
using static SoundBeam.CoreAudio;

namespace SoundBeam.Speakers.Audio;

/// <summary>
/// Turns what this PC plays into a steady 44.1 kHz stream of timestamped blocks for the speakers.
/// <para>
/// One thread does everything: it takes each packet Windows hands over (WASAPI loopback on the default output) and, on
/// the same wake-up, sends on everything up to <see cref="FeedDelay"/> ago. Reading goes through a
/// <see cref="SyncedReader"/>, so 44,100 frames go out per second of this PC's clock however the sound card's clock
/// drifts, and each block's time is the moment its sound was played here. While nothing plays Windows hands over
/// nothing, and silence is sent instead, so speakers get an unbroken stream as they do from the phone.
/// </para>
/// </summary>
public sealed class LoopbackFeed : ISoundSource
{
    public const int Rate = 44100;

    /// <summary>How far behind capture the feed reads, so the packets it needs have always arrived.</summary>
    public const double FeedDelay = 0.04;

    private static readonly double TickSeconds = 1.0 / Stopwatch.Frequency;

    /// <summary>Seconds on this PC's performance counter: the clock blocks, Windows' packets and AirPlay all use.</summary>
    public static double Now => Stopwatch.GetTimestamp() * TickSeconds;

    private readonly Action<PcmBlock> _sink;
    private readonly Action<string> _log;
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private volatile bool _running = true;
    private volatile bool _defaultChanged;
    private WavRecorder? _recorder;

    // The open capture (feed thread only)
    private IAudioClient? _client;
    private IAudioCaptureClient? _capture;
    private Format? _format;
    private StereoRing? _ring;
    private Timeline? _timeline;
    private SyncedReader? _reader;
    private double _retryAt;
    private bool _heard;
    private float[] _stereo = new float[4096];
    private float[] _out = new float[Rate / 2];

    // The way without waiting
    private readonly DirectSound _direct = new();
    private Func<bool>? _hurry;
    private Action<PcmBlock>? _atOnce;

    // The steady output clock
    private double _t0;
    private long _written;

    public LoopbackFeed(Action<PcmBlock> sink, Action<string> log)
    {
        _sink = sink;
        _log = log;
        _thread = new Thread(Run) { IsBackground = true, Name = "SoundBeam speakers feed", Priority = ThreadPriority.AboveNormal };
    }

    public Equalizer Eq { get; } = new(Rate);

    /// <summary>Records what goes out while set.</summary>
    public WavRecorder? Recorder
    {
        get => Volatile.Read(ref _recorder);
        set => Volatile.Write(ref _recorder, value);
    }

    /// <summary>The output being captured (Windows' default for media); null while this PC has none.</summary>
    public string? OutputId { get; private set; }

    /// <summary>The captured output changed (raised on the feed thread; argument = the new output's id or null).</summary>
    public event Action<string?>? OutputChanged;

    public void AtOnce(Func<bool> wanted, Action<PcmBlock> sink)
    {
        _atOnce = sink;
        _hurry = wanted;
    }

    public bool Plays => _direct.Plays(Now);

    public void Start() => _thread.Start();

    private void Run()
    {
        IntPtr mmcss = Mmcss.Enter();
        IMMDeviceEnumerator? en = null;
        Watcher? watcher = null;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            watcher = new Watcher(this);
            try { en.RegisterEndpointNotificationCallback(watcher); } catch (Exception e) { _log("speakers: can't watch the default output: " + e.Message); }
            _t0 = Now;
            while (_running)
            {
                if (_defaultChanged)
                {
                    _defaultChanged = false;
                    Close();
                    _retryAt = 0;
                }
                if (_client == null && Now >= _retryAt) Open(en);
                // Windows signals each packet (every 10 ms) while sound plays; in silence the timeout keeps the feed going.
                _wake.WaitOne(10);
                if (!_running) break;
                if (_client != null)
                {
                    try { Drain(); }
                    catch (Exception e)
                    {
                        _log("speakers: capture stopped (" + e.Message + "), reopening");
                        Close();
                        _retryAt = Now + 0.3;
                    }
                }
                if (_hurry?.Invoke() == true) _direct.Idle(Now, _atOnce!);
                Feed();
            }
        }
        catch (Exception e) { _log("speakers feed: " + e); }
        finally
        {
            Close();
            if (en != null && watcher != null) try { en.UnregisterEndpointNotificationCallback(watcher); } catch { }
            ReleaseCom(en);
            Mmcss.Leave(mmcss);
        }
    }

    private void Open(IMMDeviceEnumerator en)
    {
        IMMDevice? dev = DefaultOutput(en);
        string? id = null;
        IntPtr mix = IntPtr.Zero;
        try
        {
            if (dev == null)
            {
                _retryAt = Now + 2;
                SetOutput(null);
                return;
            }
            id = Id(dev);
            var client = Activate<IAudioClient>(dev);
            client.GetMixFormat(out mix);
            var format = Format.Read(mix);
            client.Initialize(0 /*shared*/, AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK, 2_000_000, 0, mix, IntPtr.Zero);
            client.SetEventHandle(_wake.SafeWaitHandle.DangerousGetHandle());
            var iid = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref iid, out var cap);
            client.Start();
            _client = client;
            _capture = (IAudioCaptureClient)cap;
            if (_format == null || _format.Rate != format.Rate || _ring == null)
            {
                _ring = new StereoRing(format.Rate * 2);
                _timeline = new Timeline(format.Rate);
                _reader = new SyncedReader(_ring, _timeline, format.Rate, Rate);
            }
            else _timeline!.Reset();
            _format = format;
            _heard = false;
            _log($"speakers: capturing {format}");
            SetOutput(id);
        }
        catch (Exception e)
        {
            _log("speakers: can't capture the output: " + e.Message);
            Close();
            _retryAt = Now + 2;
            SetOutput(id);
        }
        finally
        {
            if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
            ReleaseCom(dev);
        }
    }

    private void SetOutput(string? id)
    {
        if (id == OutputId) return;
        OutputId = id;
        try { OutputChanged?.Invoke(id); } catch (Exception e) { _log("speakers: " + e.Message); }
    }

    private void Close()
    {
        if (_client != null) try { _client.Stop(); } catch { }
        ReleaseCom(_capture);
        ReleaseCom(_client);
        _capture = null;
        _client = null;
    }

    /// <summary>Takes every packet Windows has ready into the ring, noting when it was played.</summary>
    private unsafe void Drain()
    {
        IAudioCaptureClient cap = _capture!;
        Format f = _format!;
        while (true)
        {
            Marshal.ThrowExceptionForHR(cap.GetNextPacketSize(out uint size));
            if (size == 0) return;
            int hr = cap.GetBuffer(out IntPtr data, out uint n, out uint flags, out _, out ulong qpc);
            if (hr == AUDCLNT_S_BUFFER_EMPTY) return;
            Marshal.ThrowExceptionForHR(hr);
            try
            {
                int frames = (int)n;
                if (frames == 0) continue;
                double now = Now;
                // The packet's own time stamp (100 ns units of the performance counter) is exact; fall back on "just now".
                double time = qpc * 1e-7;
                if ((flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0 || qpc == 0 || Math.Abs(time - now) > 1) time = now - (double)frames / f.Rate;
                if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];
                Span<float> stereo = _stereo.AsSpan(0, frames * 2);
                if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) stereo.Clear();
                else
                {
                    f.ToStereo((byte*)data, frames, stereo);
                    if (!_heard) NoteSound(stereo);
                }
                if (_hurry?.Invoke() == true) _direct.Take(stereo, f.Rate, time, now, Eq, _atOnce!);
                Captured(stereo, time);
            }
            finally { cap.ReleaseBuffer(n); }
        }
    }

    /// <summary>Logs the first sound after the capture opens: shows it hears this PC (also while SoundBeam keeps it muted).</summary>
    private void NoteSound(ReadOnlySpan<float> stereo)
    {
        float peak = 0;
        foreach (float v in stereo) peak = Math.Max(peak, Math.Abs(v));
        if (peak < 0.001f) return;
        _heard = true;
        _log($"speakers: hearing this PC's sound (peak {peak:0.000})");
    }

    private void Captured(ReadOnlySpan<float> stereo, double time)
    {
        StereoRing ring = _ring!;
        Timeline timeline = _timeline!;
        long at = ring.WriteIndex;
        if (timeline.IsLocked)
        {
            double gap = time - timeline.TimeAt(at);
            if (gap > 0.015)
            {
                // Windows handed over nothing for a while (nothing played): count the skipped silence so the frame
                // counter keeps step with real time.
                ring.WriteSilence(Math.Min((long)Math.Round(gap * _format!.Rate), ring.Capacity * 8L));
                at = ring.WriteIndex;
                if (gap > 0.25) timeline.Reset();
            }
            else if (gap < -0.015) timeline.Reset();
        }
        timeline.Add(time, at);
        ring.Write(stereo);
    }

    /// <summary>Sends everything due: frames for this PC's clock up to now, read <see cref="FeedDelay"/> behind capture.</summary>
    private void Feed()
    {
        double now = Now;
        long target = (long)((now - _t0) * Rate);
        long due = target - _written;
        if (due <= 0) return;
        if (due > Rate / 4)
        {
            // The thread was held up (sleep, a debugger): skip ahead rather than send a burst.
            _written = target - Rate / 100;
            due = Rate / 100;
        }
        int n = (int)due;
        double outTime = _t0 + (double)_written / Rate;
        if (_out.Length < n * 2) _out = new float[n * 2];
        int got;
        SyncedReader? reader = _reader;
        if (reader == null)
        {
            _out.AsSpan(0, n * 2).Clear();
            got = n;
        }
        else
        {
            // The feed's "device" is a perfect clock: frame j goes out at exactly outTime + j / Rate.
            reader.DelaySeconds = FeedDelay;
            reader.ReportPosition(outTime, reader.FramesWritten);
            got = reader.Read(_out, n, now, 0);
            if (got <= 0) return;
        }
        Span<float> lr = _out.AsSpan(0, got * 2);
        Eq.Process(lr);
        var pcm = new short[got * 2];
        for (int i = 0; i < pcm.Length; i++)
        {
            float v = lr[i] * 32767f;
            pcm[i] = v >= 32767f ? short.MaxValue : v <= -32768f ? short.MinValue : (short)MathF.Round(v);
        }
        _written += got;
        Recorder?.Write(pcm);
        _sink(new PcmBlock(pcm, outTime - FeedDelay));
    }

    public void Dispose()
    {
        _running = false;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(1000);
        Interlocked.Exchange(ref _recorder, null)?.Dispose();
    }

    /// <summary>Tells the feed thread when Windows' default output changes, so capture follows it.</summary>
    private sealed class Watcher(LoopbackFeed feed) : IMMNotificationClient
    {
        public void OnDefaultDeviceChanged(int flow, int role, string? id)
        {
            if (flow != eRender || role != eMultimedia) return;
            feed._defaultChanged = true;
            feed._wake.Set();
        }

        public void OnDeviceStateChanged(string id, uint state) { }
        public void OnDeviceAdded(string id) { }
        public void OnDeviceRemoved(string id) { }
        public void OnPropertyValueChanged(string id, Props.PROPERTYKEY key) { }
    }

    /// <summary>The output's mix format, and how its channels fold down to stereo.</summary>
    internal sealed class Format
    {
        private static readonly Guid FloatSubtype = new("00000003-0000-0010-8000-00AA00389B71");
        public int Rate, Channels, BlockAlign, Bytes;
        public bool Float;
        private float[] _left = [], _right = [];

        public static Format Read(IntPtr p)
        {
            var f = new Format
            {
                Channels = Marshal.ReadInt16(p, 2),
                Rate = Marshal.ReadInt32(p, 4),
                BlockAlign = Marshal.ReadInt16(p, 12),
            };
            ushort tag = (ushort)Marshal.ReadInt16(p, 0);
            int bits = Marshal.ReadInt16(p, 14);
            uint mask = 0;
            if (tag == 0xFFFE && Marshal.ReadInt16(p, 16) >= 22)
            {
                mask = (uint)Marshal.ReadInt32(p, 20);
                f.Float = Marshal.PtrToStructure<Guid>(p + 24) == FloatSubtype;
            }
            else f.Float = tag == 3;
            f.Bytes = bits / 8;
            f.Weights(mask);
            return f;
        }

        /// <summary>Front left/right as they are, centre at -3 dB to both, surrounds at half; LFE and height left out.</summary>
        private void Weights(uint mask)
        {
            _left = new float[Channels];
            _right = new float[Channels];
            if (Channels == 1)
            {
                _left[0] = _right[0] = 1;
                return;
            }
            if (System.Numerics.BitOperations.PopCount(mask) != Channels)
            {
                _left[0] = 1;
                _right[1] = 1;
                return;
            }
            int c = 0;
            for (int bit = 0; bit < 32 && c < Channels; bit++)
            {
                if ((mask & (1u << bit)) == 0) continue;
                (_left[c], _right[c]) = (1u << bit) switch
                {
                    0x1 or 0x40 => (1f, 0f),          // front left, front left of centre
                    0x2 or 0x80 => (0f, 1f),          // front right, front right of centre
                    0x4 => (0.707f, 0.707f),          // centre
                    0x10 or 0x200 => (0.5f, 0f),      // back left, side left
                    0x20 or 0x400 => (0f, 0.5f),      // back right, side right
                    0x100 => (0.354f, 0.354f),        // back centre
                    _ => (0f, 0f),                    // LFE, height
                };
                c++;
            }
        }

        public unsafe void ToStereo(byte* data, int frames, Span<float> dst)
        {
            if (Float && Bytes == 4 && Channels == 2)
            {
                new ReadOnlySpan<float>(data, frames * 2).CopyTo(dst);
                return;
            }
            for (int i = 0; i < frames; i++)
            {
                byte* frame = data + (long)i * BlockAlign;
                float l = 0, r = 0;
                for (int c = 0; c < Channels; c++)
                {
                    float v = Sample(frame + c * Bytes);
                    l += v * _left[c];
                    r += v * _right[c];
                }
                dst[2 * i] = l;
                dst[2 * i + 1] = r;
            }
        }

        private unsafe float Sample(byte* p) => Bytes switch
        {
            4 when Float => *(float*)p,
            4 => *(int*)p / 2147483648f,
            3 => ((p[0] << 8) | (p[1] << 16) | (p[2] << 24)) / 2147483648f,
            2 => *(short*)p / 32768f,
            _ => 0,
        };

        public override string ToString() => $"{Channels} ch, {Rate} Hz, {(Float ? "float" : "int")}{Bytes * 8}";
    }

    /// <summary>Asks Windows' multimedia scheduler to run the feed on time, as players do.</summary>
    private static class Mmcss
    {
        [DllImport("avrt.dll", CharSet = CharSet.Unicode)] private static extern IntPtr AvSetMmThreadCharacteristicsW(string task, ref uint index);
        [DllImport("avrt.dll")] private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

        public static IntPtr Enter()
        {
            uint index = 0;
            try { return AvSetMmThreadCharacteristicsW("Audio", ref index); } catch { return IntPtr.Zero; }
        }

        public static void Leave(IntPtr handle)
        {
            if (handle != IntPtr.Zero) try { AvRevertMmThreadCharacteristics(handle); } catch { }
        }
    }
}
