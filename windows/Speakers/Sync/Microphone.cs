using System.Runtime.InteropServices;
using SoundBeam.Speakers.Audio;
using static SoundBeam.CoreAudio;

namespace SoundBeam.Speakers.Sync;

/// <summary>The microphone can't be used; the message says why, in words for the user.</summary>
public sealed class MicrophoneException(string message) : Exception(message)
{
    public const string Blocked =
        "Windows isn't letting SoundBeam use the microphone. Turn on Settings › Privacy & security › Microphone › " +
        "Let desktop apps access your microphone, then try again.";
}

/// <summary>
/// What a microphone recorded: mono samples, and when they were captured, on <see cref="LoopbackFeed.Now"/>'s clock
/// (the one speakers are fed on). A gap (a glitch, a busy PC) is filled with silence, so frames and time keep step.
/// </summary>
public sealed class MicRecording(int rate)
{
    readonly List<(double Time, long Frame)> stamps = [];
    float[] samples = new float[rate * 8];
    int count;
    double next = double.NaN;
    float peak;

    public int Rate { get; } = rate;

    /// <summary>The loudest sample so far (0: only silence, as when Windows keeps the microphone from apps).</summary>
    public float Peak { get { lock (stamps) return peak; } }

    public int Count { get { lock (stamps) return count; } }

    /// <summary>Adds a packet whose first sample was captured at <paramref name="time"/>.</summary>
    public void Add(ReadOnlySpan<float> mono, double time)
    {
        lock (stamps)
        {
            if (!double.IsNaN(next) && time - next > 0.005)
                Append(new float[(int)Math.Min(Math.Round((time - next) * Rate), Rate * 2L)]);
            stamps.Add((time, count));
            Append(mono);
            foreach (float v in mono) peak = Math.Max(peak, Math.Abs(v));
            next = time + (double)mono.Length / Rate;
        }
    }

    void Append(ReadOnlySpan<float> s)
    {
        if (count + s.Length > samples.Length) Array.Resize(ref samples, Math.Max(samples.Length * 2, count + s.Length));
        s.CopyTo(samples.AsSpan(count));
        count += s.Length;
    }

    /// <summary>The samples from frame <paramref name="from"/> up to <paramref name="to"/>.</summary>
    public float[] Slice(int from, int to)
    {
        lock (stamps)
        {
            from = Math.Clamp(from, 0, count);
            to = Math.Clamp(to, from, count);
            return samples.AsSpan(from, to - from).ToArray();
        }
    }

    /// <summary>The frame captured at <paramref name="time"/> (0 before the first, the end after the last).</summary>
    public int FrameAt(double time)
    {
        lock (stamps)
        {
            if (stamps.Count == 0) return 0;
            int i = stamps.Count - 1;
            while (i > 0 && stamps[i].Time > time) i--;
            var (t, f) = stamps[i];
            return (int)Math.Clamp(f + Math.Round((time - t) * Rate), 0, count);
        }
    }

    /// <summary>When a frame was captured, from the packet times around it.</summary>
    public double TimeOf(double frame)
    {
        var fit = new Timeline(Rate, 1024) { MinSpacing = 0 };
        lock (stamps)
        {
            foreach (var (t, f) in stamps)
                if (Math.Abs(f - frame) < Rate * 1.0) fit.Add(t, f);
        }
        return fit.IsValid ? fit.TimeAt(frame) : double.NaN;
    }
}

/// <summary>
/// Records this PC's microphone (shared mode, without Windows' voice processing where the driver allows) for timing
/// speakers. A headset's microphone is passed over for the PC's own: it's on someone's head, and opening a Bluetooth
/// one would switch the headphones to call quality.
/// </summary>
public sealed class Microphone : IDisposable
{
    const int eCapture = 1, eConsole = 0;
    const uint DEVICE_STATE_ACTIVE = 1;
    const uint FormHeadset = 5, FormHandset = 6;

    readonly Action<string> log;
    readonly Thread thread;
    readonly ManualResetEventSlim ready = new();
    volatile bool running = true;
    string? error;

    Microphone(Action<string> log)
    {
        this.log = log;
        thread = new Thread(Run) { IsBackground = true, Name = "SoundBeam microphone" };
    }

    /// <summary>The microphone's name, as Windows shows it.</summary>
    public string Name { get; private set; } = "";

    public MicRecording Recording { get; private set; } = null!;

    /// <summary>Opens the microphone and starts recording. Throws <see cref="MicrophoneException"/>.</summary>
    public static Microphone Start(Action<string> log)
    {
        var m = new Microphone(log);
        m.thread.Start();
        if (!m.ready.Wait(TimeSpan.FromSeconds(5)))
        {
            m.Dispose();
            throw new MicrophoneException("The microphone didn't start.");
        }
        if (m.error != null)
        {
            m.Dispose();
            throw new MicrophoneException(m.error);
        }
        return m;
    }

    unsafe void Run()
    {
        IMMDeviceEnumerator? en = null;
        IMMDevice? dev = null;
        IAudioClient? client = null;
        IAudioCaptureClient? cap = null;
        IntPtr mix = IntPtr.Zero;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            dev = Choose(en) ?? throw new MicrophoneException("This PC has no microphone SoundBeam can listen with.");
            Name = Text(dev, Props.FriendlyName) ?? "Microphone";
            client = Activate<IAudioClient>(dev);
            bool raw = TryRaw(client);
            client.GetMixFormat(out mix);
            var format = LoopbackFeed.Format.Read(mix);
            client.Initialize(0 /*shared*/, 0, 10_000_000 /*1 s*/, 0, mix, IntPtr.Zero);
            var iid = typeof(IAudioCaptureClient).GUID;
            client.GetService(ref iid, out var c);
            cap = (IAudioCaptureClient)c;
            client.Start();
            Recording = new MicRecording(format.Rate);
            log($"speakers: listening with {Name} ({format}{(raw ? ", raw" : "")})");
            ready.Set();

            var stereo = new float[4096];
            var mono = new float[2048];
            while (running)
            {
                Thread.Sleep(5);
                while (true)
                {
                    Marshal.ThrowExceptionForHR(cap.GetNextPacketSize(out uint size));
                    if (size == 0) break;
                    int hr = cap.GetBuffer(out IntPtr data, out uint n, out uint flags, out _, out ulong qpc);
                    if (hr == AUDCLNT_S_BUFFER_EMPTY) break;
                    Marshal.ThrowExceptionForHR(hr);
                    try
                    {
                        int frames = (int)n;
                        if (frames == 0) continue;
                        double now = LoopbackFeed.Now;
                        // The packet's own time stamp (100 ns units of the performance counter); else "just now".
                        double time = qpc * 1e-7;
                        if ((flags & AUDCLNT_BUFFERFLAGS_TIMESTAMP_ERROR) != 0 || qpc == 0 || Math.Abs(time - now) > 1)
                            time = now - (double)frames / format.Rate;
                        if (stereo.Length < frames * 2) stereo = new float[frames * 2];
                        if (mono.Length < frames) mono = new float[frames];
                        if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0) Array.Clear(mono, 0, frames);
                        else
                        {
                            // One capsule (the first channel): mixing a mic array's capsules would blur the timing.
                            format.ToStereo((byte*)data, frames, stereo.AsSpan(0, frames * 2));
                            for (int i = 0; i < frames; i++) mono[i] = stereo[2 * i];
                        }
                        Recording.Add(mono.AsSpan(0, frames), time);
                    }
                    finally { cap.ReleaseBuffer(n); }
                }
            }
        }
        catch (MicrophoneException e) { error = e.Message; }
        catch (UnauthorizedAccessException) { error = MicrophoneException.Blocked; }
        catch (Exception e)
        {
            error = "Couldn't use the microphone: " + e.Message;
            log("speakers: microphone: " + e);
        }
        finally
        {
            if (client != null) try { client.Stop(); } catch { }
            if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
            ReleaseCom(cap);
            ReleaseCom(client);
            ReleaseCom(dev);
            ReleaseCom(en);
            ready.Set();
        }
    }

    /// <summary>Windows' default microphone, unless it's a headset's: then the PC's own.</summary>
    static IMMDevice? Choose(IMMDeviceEnumerator en)
    {
        IMMDevice? def = null;
        try { en.GetDefaultAudioEndpoint(eCapture, eConsole, out def); } catch (COMException) { }
        if (def != null && !IsHeadset(def)) return def;
        try
        {
            en.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out var all);
            all.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                all.Item(i, out var d);
                if (!IsHeadset(d))
                {
                    ReleaseCom(def);
                    ReleaseCom(all);
                    return d;
                }
                ReleaseCom(d);
            }
            ReleaseCom(all);
        }
        catch (COMException) { }
        return def;
    }

    static bool IsHeadset(IMMDevice d)
    {
        try
        {
            d.OpenPropertyStore(0, out var store);
            try { return Props.GetUInt(store, Props.FormFactor) is FormHeadset or FormHandset; }
            finally { ReleaseCom(store); }
        }
        catch { return false; }
    }

    static string? Text(IMMDevice d, Props.PROPERTYKEY key)
    {
        try
        {
            d.OpenPropertyStore(0, out var store);
            try { return Props.GetString(store, key); }
            finally { ReleaseCom(store); }
        }
        catch { return null; }
    }

    /// <summary>Asks for the microphone's sound without noise suppression, echo cancelling and gain riding, which can
    /// smear or soften the test sound. Not every driver offers it; then the usual processed sound will do.</summary>
    static bool TryRaw(IAudioClient client)
    {
        try
        {
            if (client is not IAudioClient2 c2) return false;
            var p = new AudioClientProperties { cbSize = (uint)Marshal.SizeOf<AudioClientProperties>(), eCategory = 0, Options = 1 /*raw*/ };
            c2.SetClientProperties(ref p);
            return true;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        running = false;
        if (thread.IsAlive) thread.Join(1000);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct AudioClientProperties
    {
        public uint cbSize;
        public int bIsOffload;
        public int eCategory;
        public int Options;
    }

    /// <summary>IAudioClient with Windows 8's additions (its methods first, as the interface's table has them).</summary>
    [ComImport, Guid("726778CD-F60A-4EDA-82DE-E47610CD78AA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClient2
    {
        void Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        void GetBufferSize(out uint frames);
        void GetStreamLatency(out long latency);
        void GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        void GetMixFormat(out IntPtr format);
        void GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        void Start();
        void Stop();
        void Reset();
        void SetEventHandle(IntPtr handle);
        void GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        void IsOffloadCapable(int category, [MarshalAs(UnmanagedType.Bool)] out bool capable);
        void SetClientProperties(ref AudioClientProperties properties);
        void GetBufferSizeLimits(IntPtr format, [MarshalAs(UnmanagedType.Bool)] bool eventDriven, out long min, out long max);
    }
}
