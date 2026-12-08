using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;
using Windows.Media.Control;

namespace SoundBeam.Speakers;

public enum SpeakerState { Off, Connecting, Playing, Reconnecting, NeedsPin, Failed }

/// <summary>One speaker as the tray pop-up and Settings show it.</summary>
public sealed record SpeakerView(string Id, string Name, bool On, bool Found, SpeakerState State, string? Problem, int Volume,
    int DelayMs, string Kind, string ViaId, IReadOnlyList<(string Id, string Title)> Ways, bool IsTv, bool IsPhone);

/// <summary>
/// Plays this PC's sound on network speakers, as the phone app does: AirPlay 1 and 2, Chromecast, Sonos, HEOS, DLNA,
/// AriaCast and SoundBeam Live / Receiver, several at once, each with its own volume, delay and connection type.
/// <para>
/// Like the phone (and an iPhone with AirPlay): a speaker that drops out is reconnected (after 1, 2, 4, 8, 15, 30 s);
/// when every speaker is gone the music is paused and carries on if they're back within 30 s; one that stays away
/// 5 minutes is let go, and when all are, streaming stops. Nothing here runs until Play is pressed.
/// </para>
/// </summary>
public sealed class SpeakerEngine : IDisposable
{
    const double WaitForNetwork = 15, Stable = 10, GiveUp = MusicHold.GiveUp;
    static readonly int[] RetryDelays = [1, 2, 4, 8, 15, 30];

    readonly Settings s;
    SpeakerSettings Ss => s.Speakers;
    readonly object gate = new();
    List<NetSpeaker> groups = new();
    Task<List<NetDevice>>? scanning;
    double lastScan = double.NegativeInfinity, lastRescan = double.NegativeInfinity;

    // While playing
    NetworkSession? session;
    LoopbackFeed? feed;
    PcVolume? pc;
    SongWatcher? songs;
    Timer? timer;
    readonly Dictionary<string, Speaker> live = new();
    readonly HashSet<string> pinRefused = new();
    readonly MusicHold hold = new();
    double lastSongPush;
    Timer? saveSoon;

    sealed class Speaker(string id, NetDevice device)
    {
        public readonly string Id = id;
        public NetDevice Device = device;
        public NetOutput? Output;
        public SpeakerState State = SpeakerState.Connecting;
        public string? Problem;
        public double UpSince = double.NaN, DownSince = double.NaN, NextAt;
        public bool Network, Attempting;
        public int Attempts;
        public bool IsPhone => Device.Protocol == NetProtocol.Live;
    }

    public SpeakerEngine(Settings settings)
    {
        s = settings;
        Current = this;
        // SoundBeam stopped while it kept this PC quiet (a crash, a shutdown mid-song): put the PC's volume back.
        if (Ss.Restore != null) Task.Run(() => PcVolume.RestoreKept(s, Log.Write));
    }

    /// <summary>The one engine (the hub asks it whether this PC's sound goes to speakers).</summary>
    public static SpeakerEngine? Current { get; private set; }

    /// <summary>Something changed: the list, a speaker's state, the status line. Raised on any thread.</summary>
    public event Action? Changed;

    /// <summary>Asks for the PIN a speaker shows (speaker name → PIN, null = cancelled). Called on a background thread.</summary>
    public Func<string, string?>? PinPrompt { get; set; }

    public bool Playing { get { lock (gate) return session != null || demoPlaying; } }

    /// <summary>Only for the made-up pictures (<see cref="Demo"/>): show the controls as they are while playing.</summary>
    bool demoPlaying;

    public bool Scanning => scanning is { IsCompleted: false };

    /// <summary>A sentence about what's going on (drop-outs, a stop), or null.</summary>
    public string? Status { get; private set; }

    /// <summary>This PC's sound goes to speakers (friends' phones don't count): the headphones shouldn't follow it here.</summary>
    public bool SoundOnSpeakers
    {
        get
        {
            lock (gate)
                return session != null && live.Values.Any(x => !x.IsPhone && x.State is SpeakerState.Playing or SpeakerState.Connecting or SpeakerState.Reconnecting);
        }
    }

    public WavRecorder? Recording => feed?.Recorder;

    /// <summary>Where a browser or VLC on this network can listen (while playing with the option on).</summary>
    public IReadOnlyList<string> ListenUrls
    {
        get
        {
            NetworkSession? n;
            lock (gate) n = session;
            if (n == null || !Ss.ListenInBrowser) return [];
            string? ip = LocalNetwork.Interfaces().FirstOrDefault()?.Address.ToString();
            if (ip == null) return [];
            int port;
            try { port = n.HttpPort; }
            catch (ObjectDisposedException) { return []; } // stopped meanwhile
            return n.CanEncodeAac ? [$"http://{ip}:{port}/stream.aac", $"http://{ip}:{port}/stream.wav"] : [$"http://{ip}:{port}/stream.wav"];
        }
    }

    void Raise() { try { Changed?.Invoke(); } catch (Exception e) { Log.Write("speakers: " + e); } }

    static double Now => LoopbackFeed.Now;

    // ------------------------------------------------------------------------------------------ the list

    public IReadOnlyList<SpeakerView> List()
    {
        lock (gate)
        {
            var list = new List<SpeakerView>();
            foreach (var g in groups) list.Add(View(g.Id, g.Name, g, true));
            foreach (var (id, name) in Ss.Selected)
                if (!groups.Any(g => g.Id == id)) list.Add(View(id, name, null, live.ContainsKey(id)));
            return list;
        }
    }

    SpeakerView View(string id, string name, NetSpeaker? g, bool found)
    {
        bool on = Ss.Selected.ContainsKey(id);
        live.TryGetValue(id, out var x);
        NetDevice? dev = x?.Device ?? g?.Choose(Ss.Via.GetValueOrDefault(id));
        var state = x?.State ?? SpeakerState.Off;
        string? problem = x?.Problem;
        if (x == null && on && !found) problem = Scanning ? "Looking for it…" : "Not found on this network";
        var ways = g?.Options.Select(o => (o.Id, NetSpeakers.Title(o.Protocol))).ToList() ?? [];
        return new SpeakerView(id, name, on, found, state, problem, VolumeFor(id), DelayMsFor(id),
            dev != null ? NetSpeakers.Title(dev.Protocol) : "", dev?.Id ?? "", ways, g?.IsTv ?? false, dev?.Protocol == NetProtocol.Live);
    }

    int VolumeFor(string id) => Ss.Volumes.TryGetValue(id, out int v) ? v : id.StartsWith("net:") && groups.FirstOrDefault(g => g.Id == id)?.Options[0].Protocol == NetProtocol.Live ? 100 : 50;

    int DelayMsFor(string id) => Ss.DelaysMs.GetValueOrDefault(id);

    /// <summary>Looks for speakers (about 4 s). Several calls at once share one scan.</summary>
    public Task Scan()
    {
        lock (gate)
        {
            if (scanning is { IsCompleted: false }) return scanning;
            scanning = Task.Run(() =>
            {
                var found = NetworkDiscovery.Scan(log: m => Log.Write("speakers: " + m));
                lock (gate)
                {
                    groups = NetSpeakers.Group(found);
                    lastScan = Now;
                    // Names for switched-on speakers, for the list before the next scan
                    foreach (var g in groups) if (Ss.Selected.ContainsKey(g.Id)) Ss.Selected[g.Id] = g.Name;
                }
                Log.Write($"speakers: found {groups.Count} ({string.Join(", ", groups.Select(g => g.Name))})");
                return found;
            });
            scanning.ContinueWith(_ => { Raise(); JoinFound(); }, TaskScheduler.Default);
        }
        Raise();
        return scanning;
    }

    /// <summary>Scans unless the list is recent (opening the pop-up).</summary>
    public void ScanIfOld(double maxAgeSeconds = 60)
    {
        if (Now - lastScan > maxAgeSeconds) _ = Scan();
    }

    // ------------------------------------------------------------------------------------------ choices

    public void SetOn(string id, bool on)
    {
        bool stopAll = false;
        lock (gate)
        {
            if (on)
            {
                Ss.Selected[id] = groups.FirstOrDefault(g => g.Id == id)?.Name ?? Ss.Selected.GetValueOrDefault(id) ?? id;
                if (session != null) Join(id);
            }
            else
            {
                Ss.Selected.Remove(id);
                if (session != null) Leave(id);
                stopAll = session != null && live.Count == 0 && !Ss.ListenInBrowser;
            }
        }
        SaveSoon();
        if (stopAll) Stop();
        else UpdateQuiet();
        Raise();
    }

    public void SetVolume(string id, int v)
    {
        v = Math.Clamp(v, 0, 100);
        lock (gate)
        {
            Ss.Volumes[id] = v;
            if (live.TryGetValue(id, out var x) && x.Output != null) x.Output.Volume = v;
        }
        SaveSoon();
        pc?.Show(Master());
        Raise();
    }

    public void SetDelay(string id, int ms)
    {
        ms = Math.Clamp(ms, 0, 8000);
        lock (gate)
        {
            if (ms == 0) Ss.DelaysMs.Remove(id); else Ss.DelaysMs[id] = ms;
            if (live.TryGetValue(id, out var x) && x.Output != null) x.Output.DelaySeconds = ms / 1000.0;
        }
        SaveSoon();
        Raise();
    }

    /// <summary>Connects a speaker another way (AirPlay 2, Sonos, DLNA…); reconnects it if it's playing.</summary>
    public void SetVia(string id, string deviceId)
    {
        lock (gate)
        {
            var g = groups.FirstOrDefault(x => x.Id == id);
            if (g == null) return;
            if (g.Options[0].Id == deviceId) Ss.Via.Remove(id); else Ss.Via[id] = deviceId;
            if (session != null && live.ContainsKey(id))
            {
                Leave(id);
                Join(id);
            }
        }
        SaveSoon();
        Raise();
    }

    public void SetEq(float[] gains)
    {
        Ss.Eq = gains.ToArray();
        feed?.Eq.Set(gains);
        SaveSoon();
    }

    public void SetMutePc(bool on)
    {
        Ss.MutePc = on;
        SaveSoon();
        UpdateQuiet();
    }

    public void SetListen(bool on)
    {
        Ss.ListenInBrowser = on;
        SaveSoon();
        Raise();
    }

    public void SetAirPlayBuffer(int ms)
    {
        Ss.AirPlayBufferMs = Math.Clamp(ms, 250, 4000);
        SaveSoon();
    }

    /// <summary>Settings are saved a moment after the last change (a volume slider moves in many small steps).</summary>
    void SaveSoon()
    {
        saveSoon ??= new Timer(_ => { lock (gate) s.Save(); });
        saveSoon.Change(800, Timeout.Infinite);
    }

    // ------------------------------------------------------------------------------------------ volume

    /// <summary>Average volume of the speakers playing (friends' phones excluded): what Windows' volume slider shows.</summary>
    int Master()
    {
        lock (gate)
        {
            var ids = live.Values.Where(x => !x.IsPhone).Select(x => x.Id).ToList();
            return ids.Count == 0 ? 50 : (int)Math.Round(ids.Average(VolumeFor));
        }
    }

    /// <summary>Windows' volume keys or slider: every speaker moves by the same amount, keeping their balance.</summary>
    void SetMaster(int target)
    {
        List<(string id, int v)> change;
        lock (gate)
        {
            int delta = target - Master();
            if (delta == 0) return;
            change = live.Values.Where(x => !x.IsPhone).Select(x => (x.Id, Math.Clamp(VolumeFor(x.Id) + delta, 0, 100))).ToList();
        }
        foreach (var (id, v) in change) SetVolume(id, v);
    }

    /// <summary>Keeps this PC quiet while its sound plays on speakers (not for a friend's phone: then both listen).</summary>
    void UpdateQuiet()
    {
        PcVolume? p;
        string? output;
        bool quiet;
        lock (gate)
        {
            p = pc;
            output = feed?.OutputId;
            quiet = session != null && Ss.MutePc && live.Values.Any(x => !x.IsPhone && x.State != SpeakerState.Failed);
        }
        if (p == null) return;
        if (quiet && output != null) p.Hold(output, Master());
        else p.Release();
    }

    // ------------------------------------------------------------------------------------------ play / stop

    /// <summary>Starts playing on the switched-on speakers (scanning first if they haven't been seen yet).</summary>
    public async Task Start()
    {
        lock (gate) if (session != null) return;
        if (Ss.Selected.Count == 0 && !Ss.ListenInBrowser)
        {
            Status = "Switch on a speaker first.";
            Raise();
            return;
        }
        if (Ss.Selected.Keys.Any(id => !groups.Any(g => g.Id == id))) await Scan();
        lock (gate)
        {
            if (session != null) return;
            Status = null;
            hold.Reset();
            pinRefused.Clear();
            session = new NetworkSession(new NetworkSessionOptions
            {
                Clock = () => LoopbackFeed.Now,
                AacEncoderFactory = MfAacEncoder.IsAvailable() ? () => new MfAacEncoder() : null,
                Identity = Identity(),
                LoadPairing = LoadPairing,
                SavePairing = SavePairing,
                AskPin = AskPin,
                MayAskPin = d => { lock (gate) return !live.Values.Any(x => x.Device.Id == d.Id && x.State == SpeakerState.Reconnecting); },
                SenderName = s.Name,
                AirPlayBufferSeconds = Ss.AirPlayBufferMs / 1000.0,
                Log = m => Log.Write("speakers: " + m),
            });
            feed = new LoopbackFeed(session.Write, m => Log.Write(m));
            feed.Eq.Set(Ss.Eq);
            feed.OutputChanged += _ => UpdateQuiet();
            pc = new PcVolume(s, SetMaster, Log.Write);
            feed.Start();
            foreach (string id in Ss.Selected.Keys.ToList()) Join(id);
            if (Ss.ListenInBrowser) _ = session.HttpPort; // a browser can connect right away
            songs = new SongWatcher(OnSong);
            timer = new Timer(_ => Tick(), null, 500, 500);
            NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            Log.Write($"speakers: playing on {string.Join(", ", live.Values.Select(x => x.Device.Name))}");
        }
        UpdateQuiet();
        Raise();
    }

    public void Stop(string? why = null) => Stop(why, wait: false);

    /// <param name="wait">Quitting: wait until the speakers are told and this PC has its volume back.</param>
    void Stop(string? why, bool wait)
    {
        NetworkSession? n;
        LoopbackFeed? f;
        PcVolume? p;
        lock (gate)
        {
            n = session;
            if (n == null) return;
            f = feed;
            p = pc;
            session = null;
            feed = null;
            pc = null;
            timer?.Dispose();
            timer = null;
            songs?.Dispose();
            songs = null;
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            live.Clear();
            // Streaming ended while the music was held for missing speakers: it stays paused.
            hold.Reset();
            pauser.Forget();
            Status = why;
        }
        var rec = f?.Recorder;
        f?.Dispose();
        if (rec != null) Status ??= $"Recording saved: {rec.Path}";
        var restored = p?.Release();
        // Receivers get their TEARDOWN / stop in the background (up to 3 s).
        var told = Task.Run(() => { try { n.Dispose(); } catch (Exception e) { Log.Write("speakers: stop: " + e.Message); } });
        if (wait) Task.WaitAll([told, restored ?? Task.CompletedTask], TimeSpan.FromSeconds(4));
        Log.Write("speakers: stopped" + (why != null ? ": " + why : ""));
        Raise();
    }

    public void ToggleRecording()
    {
        LoopbackFeed? f;
        lock (gate) f = feed;
        if (f == null) return;
        if (f.Recorder is { } r)
        {
            f.Recorder = null;
            r.Dispose();
            Status = $"Recording saved: {r.Path}";
        }
        else
        {
            try
            {
                f.Recorder = WavRecorder.CreateInMusic();
                Status = null;
            }
            catch (Exception e) { Status = "Can't record: " + e.Message; }
        }
        Raise();
    }

    /// <summary>Adds a switched-on speaker to the session (lock held).</summary>
    void Join(string id)
    {
        if (session == null || live.ContainsKey(id)) return;
        var g = groups.FirstOrDefault(x => x.Id == id);
        if (g == null) return; // not found (yet): joins after the next scan
        var x = new Speaker(id, g.Choose(Ss.Via.GetValueOrDefault(id)));
        live[id] = x;
        Connect(x);
    }

    /// <summary>Switched-on speakers a scan just found join a running session.</summary>
    void JoinFound()
    {
        lock (gate)
        {
            if (session == null) return;
            foreach (string id in Ss.Selected.Keys) if (!live.ContainsKey(id)) Join(id);
        }
        UpdateQuiet();
        Raise();
    }

    void Leave(string id)
    {
        if (!live.Remove(id, out _)) return;
        session?.Remove(id);
    }

    void Connect(Speaker x)
    {
        var o = session!.Add(x.Id, x.Device, VolumeFor(x.Id), DelayMsFor(x.Id) / 1000.0);
        x.Output = o;
        o.StateChanged += OnOutputState;
        // It may have changed before the handler was attached; look again outside the caller's lock.
        Task.Run(() => OnOutputState(o));
    }

    // ------------------------------------------------------------------------------------------ drop-outs

    void OnOutputState(NetOutput o)
    {
        lock (gate)
        {
            var x = live.Values.FirstOrDefault(v => ReferenceEquals(v.Output, o));
            if (x == null) return; // an output that was replaced or stopped
            double now = Now;
            switch (o.State)
            {
                case OutputState.Connecting when !x.Attempting:
                    x.State = SpeakerState.Connecting;
                    break;
                case OutputState.WaitingForPin:
                    x.State = SpeakerState.NeedsPin;
                    x.Problem = "Type the code the speaker shows";
                    break;
                case OutputState.Playing:
                    if (x.Attempting) Log.Write($"speakers: {x.Device.Name} is back");
                    x.Attempting = false;
                    x.Attempts = 0;
                    x.State = SpeakerState.Playing;
                    x.Problem = null;
                    x.UpSince = now;
                    x.DownSince = double.NaN;
                    break;
                case OutputState.Failed when x.Attempting:
                    // One reconnect attempt failed
                    x.Attempting = false;
                    x.Output = null;
                    session?.Remove(x.Id);
                    if (pinRefused.Remove(x.Device.Id))
                        Fail(x, "needs pairing again: switch it off and on to enter the code");
                    else x.NextAt = now + RetryDelays[Math.Min(x.Attempts - 1, RetryDelays.Length - 1)];
                    break;
                case OutputState.Failed when x.State == SpeakerState.Playing:
                    Lost(x, o.Problem ?? "the speaker stopped answering", now);
                    break;
                case OutputState.Failed:
                    Fail(x, o.Problem ?? "couldn't connect");
                    break;
            }
        }
        UpdateQuiet();
        Raise();
        Tick();
    }

    /// <summary>A playing speaker stopped answering (lock held).</summary>
    void Lost(Speaker x, string reason, double now)
    {
        bool offline = !Reachable(x.Device.Host);
        bool stable = !double.IsNaN(x.UpSince) && now - x.UpSince >= Stable;
        x.Output = null;
        session?.Remove(x.Id);
        if (!stable && !offline)
        {
            // Dropped straight after connecting: a real problem, not a drop-out
            Fail(x, reason);
            return;
        }
        x.State = SpeakerState.Reconnecting;
        x.Problem = offline ? "Wi-Fi lost" : reason;
        x.Network = offline;
        x.DownSince = now;
        x.NextAt = now + (offline ? WaitForNetwork : RetryDelays[0]);
        Log.Write($"speakers: lost {x.Device.Name} ({x.Problem}), reconnecting");
    }

    void Fail(Speaker x, string why)
    {
        x.State = SpeakerState.Failed;
        x.Problem = why;
        x.Attempting = false;
        if (x.Output != null) session?.Remove(x.Id);
        x.Output = null;
        Log.Write($"speakers: {x.Device.Name}: {why}");
    }

    /// <summary>Every half second while playing, and after every change: reconnects, and looks after the music.</summary>
    void Tick()
    {
        string? stop = null;
        lock (gate)
        {
            if (session == null) return;
            double now = Now;
            bool anyUp = live.Values.Any(v => v.State == SpeakerState.Playing);
            foreach (var x in live.Values)
            {
                if (x.State != SpeakerState.Reconnecting || x.Attempting) continue;
                if (anyUp && now - x.DownSince >= GiveUp)
                {
                    // The other speakers still play: let this one go, as an iPhone does
                    Fail(x, "out of reach for 5 minutes");
                    continue;
                }
                if (now >= x.NextAt) Attempt(x, now);
            }
            int speakers = live.Values.Count(v => v.State is SpeakerState.Playing or SpeakerState.Reconnecting);
            int down = live.Values.Count(v => v.State == SpeakerState.Reconnecting);
            bool wifi = live.Values.Any(v => v.State == SpeakerState.Reconnecting && v.Network);
            switch (hold.Update(now, speakers, down))
            {
                case MusicHold.Action.Pause:
                    pauser.Pause();
                    Status = wifi ? "Wi-Fi lost. Your music is paused until your speakers are back."
                        : "Your speakers stopped answering. Your music is paused until they're back.";
                    break;
                case MusicHold.Action.Resume:
                    pauser.Resume();
                    Status = "Reconnected. Your music carries on.";
                    break;
                case MusicHold.Action.KeepPaused:
                    pauser.Forget();
                    break;
                case MusicHold.Action.Back:
                    Status = "Your speakers are back. Press play to continue.";
                    break;
                case MusicHold.Action.Stop:
                    pauser.Forget();
                    stop = "SoundBeam stopped: your speakers were out of reach for 5 minutes";
                    break;
            }
            // AirPlay's progress bar: the position again every 10 s
            if (now - lastSongPush >= 10 && songs?.Song is { Playing: true } song)
            {
                lastSongPush = now;
                session.SetSong(song);
            }
        }
        if (stop != null) Stop(stop);
    }

    /// <summary>One reconnect attempt (lock held).</summary>
    void Attempt(Speaker x, double now)
    {
        // A rescan may have found the speaker at a new address
        var dev = groups.FirstOrDefault(g => g.Id == x.Id)?.Options.FirstOrDefault(o => o.Id == x.Device.Id) ?? x.Device;
        if (!Reachable(dev.Host))
        {
            // No network to reach it on: try again later
            x.NextAt = now + WaitForNetwork;
            return;
        }
        x.Device = dev;
        x.Attempting = true;
        x.Attempts++;
        Connect(x);
    }

    /// <summary>Network addresses changed (Wi-Fi lost or back, another network).</summary>
    void OnNetworkChanged(object? sender, EventArgs e)
    {
        bool rescan = false;
        lock (gate)
        {
            if (session == null) return;
            double now = Now;
            foreach (var x in live.Values.ToList())
            {
                bool reach = Reachable(x.Device.Host);
                if (!reach && x.State is SpeakerState.Playing or SpeakerState.Connecting)
                {
                    // Every speaker on the lost network is gone now, not when its connection times out
                    x.UpSince = now - Stable;
                    Lost(x, "Wi-Fi lost", now);
                }
                else if (reach && x.State == SpeakerState.Reconnecting)
                {
                    // Back: reconnect now instead of at the next retry
                    x.Attempts = 0;
                    x.NextAt = now;
                    rescan = true;
                }
            }
            // A restarted router may have given the speakers new addresses
            if (rescan && now - lastRescan > 30) lastRescan = now;
            else rescan = false;
        }
        if (rescan) _ = Scan();
        Raise();
        Tick();
    }

    /// <summary>This PC has a network path to <paramref name="host"/> right now (names and unknown forms: assume yes).</summary>
    static bool Reachable(string host)
    {
        if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return true;
        uint h = Be(ip);
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var u in ni.GetIPProperties().UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork || u.IPv4Mask == null) continue;
                    uint m = Be(u.IPv4Mask);
                    if (m != 0 && (Be(u.Address) & m) == (h & m)) return true;
                }
            }
        }
        catch { return true; }
        return false;
    }

    static uint Be(IPAddress a)
    {
        byte[] b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    // ------------------------------------------------------------------------------------------ song info

    void OnSong(NowPlaying song)
    {
        NetworkSession? n;
        lock (gate)
        {
            n = session;
            lastSongPush = Now;
        }
        n?.SetSong(song);
    }

    // ------------------------------------------------------------------------------------------ AirPlay pairing

    PairingIdentity Identity()
    {
        if (Ss.AirPlayId is { Length: > 0 } id && Ss.AirPlaySeed is { Length: 64 } seed)
            return new PairingIdentity(id, Convert.FromHexString(seed));
        var created = PairingIdentity.Create();
        Ss.AirPlayId = created.PairingId;
        Ss.AirPlaySeed = Convert.ToHexString(created.Seed);
        s.Save();
        return created;
    }

    PairedAccessory? LoadPairing(string deviceId)
    {
        if (!Ss.Pairings.TryGetValue(deviceId, out var v)) return null;
        var parts = v.Split('|');
        return parts.Length == 2 ? new PairedAccessory(parts[0], Convert.FromHexString(parts[1])) : null;
    }

    void SavePairing(string deviceId, PairedAccessory? a)
    {
        lock (gate)
        {
            if (a == null) Ss.Pairings.Remove(deviceId);
            else Ss.Pairings[deviceId] = $"{a.AccessoryId}|{Convert.ToHexString(a.PublicKey)}";
            s.Save();
        }
    }

    string? AskPin(NetDevice d)
    {
        lock (gate)
        {
            if (live.Values.Any(x => x.Device.Id == d.Id && x.State == SpeakerState.Reconnecting))
            {
                pinRefused.Add(d.Id);
                return null;
            }
        }
        Raise();
        return PinPrompt?.Invoke(NetSpeakers.CleanName(d.Name));
    }

    // ------------------------------------------------------------------------------------------ pausing the music

    readonly MusicPauser pauser = new();

    /// <summary>
    /// Pauses what plays on this PC while every speaker is gone, and lets it carry on when they're back soon, through
    /// Windows' media controls (the phone uses audio focus for the same).
    /// </summary>
    sealed class MusicPauser
    {
        // Only touched by the steps, which run one after another
        readonly List<GlobalSystemMediaTransportControlsSession> paused = new();
        readonly object gate = new();
        Task chain = Task.CompletedTask;

        /// <summary>Runs after the step before it finished, so a quick pause-then-resume can't overtake itself.</summary>
        void Then(Func<Task> step)
        {
            lock (gate) chain = chain.ContinueWith(_ => step(), TaskScheduler.Default).Unwrap();
        }

        public void Pause() => Then(async () =>
        {
            try
            {
                var m = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                foreach (var x in m.GetSessions())
                {
                    if (x.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
                    if (!await x.TryPauseAsync()) continue;
                    paused.Add(x);
                    Log.Write($"speakers: paused {x.SourceAppUserModelId} while the speakers are gone");
                }
            }
            catch (Exception e) { Log.Write("speakers: pause: " + e.Message); }
        });

        public void Resume() => Then(async () =>
        {
            foreach (var x in paused)
                try { await x.TryPlayAsync(); } catch { } // the app closed meanwhile
            paused.Clear();
        });

        /// <summary>Lets go without restarting the music (a long drop-out, or streaming stopped meanwhile).</summary>
        public void Forget() => Then(() =>
        {
            paused.Clear();
            return Task.CompletedTask;
        });
    }

    /// <summary>For the --demo-window pictures: a made-up list of speakers, some of them in a made-up state.</summary>
    internal void Demo(List<NetDevice> devices, IEnumerable<(string Id, SpeakerState State, string? Problem)> states, bool playing = false)
    {
        lock (gate)
        {
            groups = NetSpeakers.Group(devices);
            lastScan = Now;
            demoPlaying = playing;
            foreach (var (id, state, problem) in states)
                live[id] = new Speaker(id, groups.First(g => g.Id == id).Options[0]) { State = state, Problem = problem };
        }
    }

    public void Dispose()
    {
        Stop(null, wait: true);
        saveSoon?.Dispose();
        lock (gate) s.Save();
    }
}

/// <summary>The phone's rules for the music while speakers are gone.</summary>
internal sealed class MusicHold
{
    public const double PauseAfter = 1, ResumeWithin = 30, GiveUp = 300;

    public enum Action { None, Pause, Resume, KeepPaused, Back, Stop }

    double allDownSince = double.NaN, pausedAt = double.NaN;
    bool kept, stopped;

    public void Reset()
    {
        allDownSince = pausedAt = double.NaN;
        kept = stopped = false;
    }

    public Action Update(double now, int speakers, int down)
    {
        if (stopped) return Action.None;
        if (speakers == 0 || down < speakers)
        {
            allDownSince = double.NaN;
            if (!double.IsNaN(pausedAt))
            {
                pausedAt = double.NaN;
                return Action.Resume;
            }
            if (kept)
            {
                kept = false;
                return speakers > 0 ? Action.Back : Action.None;
            }
            return Action.None;
        }
        if (double.IsNaN(allDownSince)) allDownSince = now;
        double gone = now - allDownSince;
        if (gone >= GiveUp)
        {
            stopped = true;
            return Action.Stop;
        }
        if (double.IsNaN(pausedAt) && !kept && gone >= PauseAfter)
        {
            pausedAt = now;
            return Action.Pause;
        }
        if (!double.IsNaN(pausedAt) && now - pausedAt >= ResumeWithin)
        {
            pausedAt = double.NaN;
            kept = true;
            return Action.KeepPaused;
        }
        return Action.None;
    }
}
