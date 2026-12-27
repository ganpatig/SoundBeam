using System.Runtime.InteropServices;
using static SoundBeam.CoreAudio;

namespace SoundBeam;

/// <summary>
/// Tells when something starts to play on this PC, and when it stops, without looking all the time: apps with media
/// controls say so themselves (<see cref="Media"/>), and Windows says when any other app opens its sound. Only while an
/// app has its sound open is the level looked at, once a second.
/// </summary>
public sealed class SoundWatch : IDisposable
{
    readonly object gate = new();
    readonly Listener listener;
    readonly System.Threading.Timer look;
    IMMDeviceEnumerator? en;
    IAudioSessionManager2? manager;
    readonly List<(IAudioSessionControl Session, SessionEvents Events)> sessions = new();
    int open, loudFor, quietFor;
    bool sounding, disposed;

    /// <summary>Playback started here: play was pressed, or an app started to sound (true = Windows' media controls say so).</summary>
    public event Action<bool>? Started;
    public event Action? Changed;
    /// <summary>Windows' outputs changed: one connected or left, or another one is the default now.</summary>
    public event Action? OutputsChanged;

    public bool Playing => Media.Playing || sounding;

    public SoundWatch()
    {
        listener = new Listener(this);
        look = new System.Threading.Timer(_ => Look());
        Media.PlaybackStarted += OnPlay;
        Media.PlayingChanged += OnChange;
        _ = Media.Watch();
        Task.Run(Attach);
    }

    void OnPlay() => Started?.Invoke(true);
    void OnChange() => Changed?.Invoke();

    /// <summary>Follows the apps on the default output (again when another output becomes that).</summary>
    void Attach()
    {
        lock (gate)
        {
            if (disposed) return;
            Detach();
            try
            {
                if (en == null)
                {
                    en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                    en.RegisterEndpointNotificationCallback(listener);
                }
                if (DefaultOutput(en) is not { } dev) return;
                manager = Activate<IAudioSessionManager2>(dev);
                ReleaseCom(dev);
                manager.RegisterSessionNotification(listener);
                manager.GetSessionEnumerator(out var all); // without this Windows doesn't start telling
                all.GetCount(out int n);
                for (int i = 0; i < n; i++)
                {
                    all.GetSession(i, out var s);
                    Add(s, news: false);
                }
                ReleaseCom(all);
            }
            catch (Exception e) { Log.Write("sound watch: " + e.Message); }
            Count();
        }
    }

    void Detach()
    {
        foreach (var (s, ev) in sessions) try { s.UnregisterAudioSessionNotification(ev); } catch { }
        sessions.Clear();
        if (manager != null) try { manager.UnregisterSessionNotification(listener); } catch { }
        ReleaseCom(manager);
        manager = null;
    }

    void Add(IAudioSessionControl s, bool news)
    {
        // Not Windows' own dings, and not SoundBeam
        if (s is not IAudioSessionControl2 s2 || s2.IsSystemSoundsSession() == 0 || s2.GetProcessId(out uint pid) < 0 || pid == Environment.ProcessId) return;
        var ev = new SessionEvents(this);
        s.GetState(out ev.State);
        s.RegisterAudioSessionNotification(ev);
        sessions.Add((s, ev));
        if (news) Count();
    }

    /// <summary>Some app has its sound open, or none (lock held).</summary>
    void Count()
    {
        sessions.RemoveAll(x => x.Events.State == 2);
        int now = sessions.Count(x => x.Events.State == 1);
        if (now > 0 && now > open) look.Change(300, 300); // someone just started: look closely for a moment
        if (now > open) loudFor = 0;
        open = now;
    }

    /// <summary>How long the level has been up: a ding isn't playing, three quarters of a second of sound is.</summary>
    void Look()
    {
        bool started = false, stopped = false;
        lock (gate)
        {
            if (disposed) return;
            bool loud = open > 0 && BtAudio.DefaultOutputPeak() > 0.004f;
            loudFor = loud ? loudFor + 1 : 0;
            quietFor = loud ? 0 : quietFor + 1;
            if (!sounding && loudFor >= 3) started = sounding = true;
            else if (sounding && quietFor >= 3)
            {
                sounding = false;
                stopped = true;
            }
            if (open == 0 && !sounding) look.Change(Timeout.Infinite, Timeout.Infinite);
            else if (sounding || quietFor > 12) look.Change(1000, 1000);
            else look.Change(300, 300);
        }
        if (started && !Media.Playing) Started?.Invoke(false);
        if (started || stopped) Changed?.Invoke();
    }

    void OnState(SessionEvents ev, int state)
    {
        // Not in Windows' own thread: it may be waiting for this very app
        Task.Run(() => { lock (gate) { ev.State = state; if (!disposed) Count(); } });
    }

    public void Dispose()
    {
        Media.PlaybackStarted -= OnPlay;
        Media.PlayingChanged -= OnChange;
        lock (gate)
        {
            disposed = true;
            look.Dispose();
            Detach();
            if (en != null) try { en.UnregisterEndpointNotificationCallback(listener); } catch { }
            ReleaseCom(en);
            en = null;
        }
    }

    sealed class SessionEvents(SoundWatch w) : IAudioSessionEvents
    {
        public int State;
        public int OnDisplayNameChanged(string? n, IntPtr c) => 0;
        public int OnIconPathChanged(string? n, IntPtr c) => 0;
        public int OnSimpleVolumeChanged(float v, bool m, IntPtr c) => 0;
        public int OnChannelVolumeChanged(uint n, IntPtr v, uint i, IntPtr c) => 0;
        public int OnGroupingParamChanged(IntPtr p, IntPtr c) => 0;
        public int OnStateChanged(int state) { w.OnState(this, state); return 0; }
        public int OnSessionDisconnected(int reason) { w.OnState(this, 2); return 0; }
    }

    sealed class Listener(SoundWatch w) : IMMNotificationClient, IAudioSessionNotification
    {
        public int OnSessionCreated(IAudioSessionControl s)
        {
            Task.Run(() =>
            {
                lock (w.gate)
                    if (!w.disposed && w.manager != null) try { w.Add(s, news: true); } catch (Exception e) { Log.Write("sound watch: " + e.Message); }
            });
            return 0;
        }

        public void OnDefaultDeviceChanged(int flow, int role, string? id)
        {
            if (flow != eRender || role != eMultimedia) return;
            Task.Run(w.Attach);
            w.OutputsChanged?.Invoke();
        }
        public void OnDeviceStateChanged(string id, uint state) => w.OutputsChanged?.Invoke();
        public void OnDeviceAdded(string id) => w.OutputsChanged?.Invoke();
        public void OnDeviceRemoved(string id) => w.OutputsChanged?.Invoke();
        public void OnPropertyValueChanged(string id, Props.PROPERTYKEY key) { }
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionManager2
    {
        void GetAudioSessionControl(IntPtr id, uint flags, out IAudioSessionControl s);
        void GetSimpleAudioVolume(IntPtr id, uint flags, [MarshalAs(UnmanagedType.IUnknown)] out object v);
        void GetSessionEnumerator(out IAudioSessionEnumerator e);
        void RegisterSessionNotification(IAudioSessionNotification n);
        void UnregisterSessionNotification(IAudioSessionNotification n);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEnumerator
    {
        void GetCount(out int n);
        void GetSession(int i, out IAudioSessionControl s);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl
    {
        void GetState(out int state);
        void GetDisplayName(out IntPtr s);
        void SetDisplayName(IntPtr s, IntPtr c);
        void GetIconPath(out IntPtr s);
        void SetIconPath(IntPtr s, IntPtr c);
        void GetGroupingParam(out Guid g);
        void SetGroupingParam(IntPtr g, IntPtr c);
        void RegisterAudioSessionNotification(IAudioSessionEvents e);
        void UnregisterAudioSessionNotification(IAudioSessionEvents e);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName(out IntPtr s);
        void SetDisplayName(IntPtr s, IntPtr c);
        void GetIconPath(out IntPtr s);
        void SetIconPath(IntPtr s, IntPtr c);
        void GetGroupingParam(out Guid g);
        void SetGroupingParam(IntPtr g, IntPtr c);
        void RegisterAudioSessionNotification(IAudioSessionEvents e);
        void UnregisterAudioSessionNotification(IAudioSessionEvents e);
        void GetSessionIdentifier(out IntPtr s);
        void GetSessionInstanceIdentifier(out IntPtr s);
        [PreserveSig] int GetProcessId(out uint pid);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, Guid("641DD20B-4D41-49CC-ABA3-174B9477BB08"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionNotification
    {
        [PreserveSig] int OnSessionCreated(IAudioSessionControl s);
    }

    [ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionEvents
    {
        [PreserveSig] int OnDisplayNameChanged([MarshalAs(UnmanagedType.LPWStr)] string? n, IntPtr c);
        [PreserveSig] int OnIconPathChanged([MarshalAs(UnmanagedType.LPWStr)] string? n, IntPtr c);
        [PreserveSig] int OnSimpleVolumeChanged(float v, [MarshalAs(UnmanagedType.Bool)] bool muted, IntPtr c);
        [PreserveSig] int OnChannelVolumeChanged(uint n, IntPtr v, uint i, IntPtr c);
        [PreserveSig] int OnGroupingParamChanged(IntPtr p, IntPtr c);
        [PreserveSig] int OnStateChanged(int state);
        [PreserveSig] int OnSessionDisconnected(int reason);
    }
}
