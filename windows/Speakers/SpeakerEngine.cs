using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;
using SoundBeam.Speakers.Sync;

namespace SoundBeam.Speakers;

public enum SpeakerState { Off, Connecting, Playing, Reconnecting, NeedsPin }

/// <summary>One speaker as the list shows it. A finished picture: nothing in it changes later.</summary>
/// <param name="On">Chosen here: it plays from this PC, or is about to.</param>
public sealed record SpeakerView(string Id, string Name, bool On, SpeakerState State, string? Problem, int Volume, bool HasVolume, bool IsTv, bool IsPhone)
{
    /// <summary>One of your other devices plays on it.</summary>
    public string? PeerName { get; init; }
    /// <summary>What it plays for someone else ("Song - Artist", "YouTube").</summary>
    public string? Doing { get; init; }
    /// <summary>The ids it has on every device, to tell that a Bluetooth entry or another device's speaker is the same one.</summary>
    public IReadOnlyList<string> Ids { get; init; } = [];
    public string Kind { get; init; } = "";
    public string ViaId { get; init; } = "";
    public IReadOnlyList<(string Id, string Title)> Ways { get; init; } = [];
    public int DelayMs { get; init; }
}

/// <summary>What the engine takes from Windows and the network. The tests hand in their own: no real sound, volume or search.</summary>
internal sealed class EngineParts
{
    public Func<Action<PcmBlock>, ISoundSource> Sound = write => new LoopbackFeed(write, Log.Write);
    public Func<Settings, Action<int>, Action, PcVolume?> Volume = (s, set, mute) => new PcVolume(s, set, mute, Log.Write);
    public Func<Action<IReadOnlyList<NetDevice>>, List<NetDevice>> Search = found => NetworkDiscovery.Scan(log: m => Log.Write("speakers: " + m), found: found);
    public Func<NetDevice, TimeSpan, bool> Answers = SpeakerMemory.Answers;
    /// <summary>The volume keys, and the apps' own playback (what plays, and pausing it).</summary>
    public bool Keys = true, Media = true;
    /// <summary>Pauses the music for good; null: through Windows' media controls.</summary>
    public Func<Task>? PauseMusic;
    public System.Net.IPAddress HttpBind = System.Net.IPAddress.Any;
    public int HttpPort = 8765;
}

/// <summary>
/// Plays this PC's sound on network speakers, as the phone app does: AirPlay 1 and 2, Chromecast, Sonos, HEOS, DLNA,
/// AriaCast and SoundBeam Live / Receiver, several at once, each with its own volume, delay and connection type.
/// <para>
/// Choosing a speaker is all it takes: it connects, and when it can be heard this PC (or the speaker before it) goes
/// quiet. One that drops out is reconnected (after 1, 2, 4, 8, 15, 30 s); when every speaker is gone the music is
/// paused and carries on if they're back within 30 s; one that stays away 5 minutes is let go.
/// </para>
/// <para>Nothing here runs while nothing plays. Every method may be called from any thread and returns at once.</para>
/// </summary>
public sealed partial class SpeakerEngine : IDisposable
{
    const double WaitForNetwork = 15, Stable = 10, GiveUp = MusicHold.GiveUp;
    static readonly int[] RetryDelays = [1, 2, 4, 8, 15, 30];

    readonly Settings s;
    readonly EngineParts parts;
    SpeakerSettings Ss => s.Speakers;

    /// <summary>Held only for a moment, never while anything waits for a speaker, the network, Windows or the disk.</summary>
    readonly object gate = new();
    readonly SpeakerMemory memory;
    List<NetSpeaker> groups => memory.Here;
    Task? searching;
    double lastSearch = double.NegativeInfinity, lastRescan = double.NegativeInfinity;

    /// <summary>The speakers chosen now (id, name).</summary>
    readonly Dictionary<string, string> chosen = new();
    /// <summary>Chosen, but not connecting yet: another device lets go of it first, or playing is just being set up.</summary>
    readonly HashSet<string> coming = new();
    /// <summary>Speakers that play on until the one that replaces them can be heard (old id, new id).</summary>
    readonly Dictionary<string, string> leaving = new();
    /// <summary>The last speaker went to another device: this PC stays silent until its music has paused, or that would start up here.</summary>
    bool pausing;
    /// <summary>Why a speaker didn't play, shown next to it for a while.</summary>
    readonly Dictionary<string, (string Text, double At)> problems = new();

    // While playing
    NetworkSession? session;
    ISoundSource? feed;
    PcVolume? pc;
    SongWatcher? songs;
    Timer? timer;
    readonly object opening = new();
    readonly Dictionary<string, Speaker> live = new();
    readonly HashSet<string> pinRefused = new();
    readonly MusicHold hold = new();
    double lastSongPush;
    Timer? saveSoon;
    bool listening;

    // Lining the speakers up with the microphone
    readonly TestSound test = new();
    readonly OutputLag lag = new(Log.Write);
    CancellationTokenSource? syncCancel;
    bool syncing;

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
        /// <summary>From then on it can be heard: it plays, and its buffer has filled.</summary>
        public double AudibleAt = double.PositiveInfinity;
        /// <summary>The volume was changed here while the speaker was away: it gets that one when it's back.</summary>
        public bool VolumeChosen;
        /// <summary>The address this PC's AirPlay session had on the speaker (see <see cref="NoteOurUri"/>).</summary>
        public string? OurUri;
        public bool IsPhone => Device.Protocol == NetProtocol.Live;
    }

    public SpeakerEngine(Settings settings) : this(settings, new EngineParts()) { }

    internal SpeakerEngine(Settings settings, EngineParts parts)
    {
        s = settings;
        this.parts = parts;
        memory = new SpeakerMemory(Ss.Known);
        pauser = new MusicPauser(parts.Media);
        Current = this;
        // SoundBeam ended while it kept this PC quiet (it was stopped, a shutdown mid-song): put the PC's volume back.
        if (Ss.Restore != null) Task.Run(() => PcVolume.RestoreKept(s, Log.Write));
    }

    /// <summary>The one engine (the hub asks it whether this PC's sound goes to speakers).</summary>
    public static SpeakerEngine? Current { get; private set; }

    /// <summary>Something changed: the list, a speaker's state, the notice. Raised on any thread.</summary>
    public event Action? Changed;

    /// <summary>Asks for the PIN a speaker shows (speaker name → PIN, null = cancelled). Called on a background thread.</summary>
    public Func<string, string?>? PinPrompt { get; set; }

    /// <summary>This PC's sound goes somewhere, or is about to (speakers, a browser, a recording).</summary>
    public bool Playing { get { lock (gate) return session != null || chosen.Count > 0; } }

    public bool Searching => searching is { IsCompleted: false };

    /// <summary>A sentence about what just happened (a drop-out, a stop), or null.</summary>
    public string? Notice { get; private set; }

    /// <summary>The song this PC plays, while it plays on speakers.</summary>
    public NowPlaying? Song => songs?.Song;

    /// <summary>This PC's sound goes to speakers (friends' phones don't count): the headphones shouldn't follow it here.</summary>
    public bool SoundOnSpeakers
    {
        get { lock (gate) return session != null && live.Values.Any(x => !x.IsPhone); }
    }

    public WavRecorder? Recording => feed?.Recorder;

    /// <summary>Where a browser or VLC on this network can listen (while that's switched on).</summary>
    public IReadOnlyList<string> ListenUrls
    {
        get
        {
            NetworkSession? n;
            lock (gate) n = listening ? session : null;
            if (n == null) return [];
            string? ip = LocalNetwork.Interfaces().FirstOrDefault()?.Address.ToString();
            if (ip == null) return [];
            try { return n.CanEncodeAac ? [n.AacUrl(ip), n.WavUrl(ip)] : [n.WavUrl(ip)]; }
            catch (ObjectDisposedException) { return []; } // stopped meanwhile
        }
    }

    void Raise()
    {
        UpdateWatches();
        try { Changed?.Invoke(); } catch (Exception e) { Log.Write("speakers: " + e); }
    }

    static double Now => LoopbackFeed.Now;

    // ------------------------------------------------------------------------------------------ the list

    Dictionary<string, DateTime> order = new();

    /// <summary>The speakers here, the ones used lately first. The order stays the same while the list is open.</summary>
    public IReadOnlyList<SpeakerView> List()
    {
        lock (gate)
        {
            var list = groups.Select(g => View(g.Id, g.Name, g)).ToList();
            foreach (var (id, name) in chosen)
                if (!groups.Any(g => g.Id == id)) list.Add(View(id, name, null));
            return list.OrderByDescending(v => order.GetValueOrDefault(v.Id)).ThenBy(v => v.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    SpeakerView View(string id, string name, NetSpeaker? g)
    {
        live.TryGetValue(id, out var x);
        bool on = chosen.ContainsKey(id) && !leaving.ContainsKey(id);
        NetDevice? dev = x?.Device ?? g?.Choose(Ss.Via.GetValueOrDefault(id));
        var state = !on ? SpeakerState.Off : x?.State ?? SpeakerState.Connecting;
        if (state == SpeakerState.Playing && Now < x!.AudibleAt) state = SpeakerState.Connecting; // its buffer still fills
        string? problem = on ? x?.Problem : null;
        if (!on && problems.TryGetValue(id, out var p) && Now - p.At < 60) problem = p.Text;
        var (volume, peer, doing) = x == null ? ElsewhereFor(id) : (null, null, null);
        return new SpeakerView(id, name, on, state, problem, volume ?? VolumeFor(id), on || volume != null, g?.IsTv ?? false, dev?.Protocol == NetProtocol.Live)
        {
            PeerName = peer,
            Doing = doing,
            Ids = IdsOf(id),
            Kind = dev != null ? KindOf(dev, x?.Output) : "",
            ViaId = dev?.Id ?? "",
            Ways = g?.Options.Select(o => (o.Id, KindOf(o, null))).ToList() ?? [],
            DelayMs = DelayMsFor(id),
        };
    }

    /// <summary>How a speaker plays: "AirPlay" for an AirPlay 2 speaker that plays over AirPlay 1 (a Sonos, or one that
    /// needed the fallback), else its kind.</summary>
    internal static string KindOf(NetDevice d, NetOutput? o) =>
        o is AirPlayOutput { IsAirPlay2: false } || d.Protocol == NetProtocol.AirPlay2 && AirPlayOutput.PrefersAirPlay1(d)
            ? NetSpeakers.Title(NetProtocol.AirPlay) : NetSpeakers.Title(d.Protocol);

    int VolumeFor(string id) => Ss.Volumes.TryGetValue(id, out int v) ? v
        : groups.FirstOrDefault(g => g.Id == id)?.Options[0].Protocol == NetProtocol.Live ? 100 : 50;

    int DelayMsFor(string id) => Ss.DelaysMs.GetValueOrDefault(id);

    /// <summary>
    /// Looks for speakers. Those from before are asked directly and show within a moment; the rest as they answer the
    /// search, which takes about 4 s. Several calls at once share one search.
    /// </summary>
    public Task Search()
    {
        lock (gate)
        {
            if (searching is { IsCompleted: false }) return searching;
            searching = Task.Run(SearchNow);
        }
        Raise();
        return searching;
    }

    void SearchNow()
    {
        var found = new HashSet<string>();
        void Here(IReadOnlyList<NetDevice> d, bool asked)
        {
            bool news;
            lock (gate)
            {
                foreach (var x in d) found.Add(x.Id);
                news = memory.Found(d, asked: asked);
            }
            if (news) Raise();
        }
        void Knock(bool here, double seconds)
        {
            List<NetDevice> ask;
            lock (gate) ask = memory.Unconfirmed(here, found);
            Task.WaitAll(ask.Select(d => Task.Run(() => { if (parts.Answers(d, TimeSpan.FromSeconds(seconds))) Here([d], asked: true); })).ToArray());
        }
        try
        {
            var before = Task.Run(() => Knock(here: false, 1.5));
            parts.Search(d => Here(d, asked: false));
            before.Wait();
            Knock(here: true, 1);
            lock (gate)
            {
                memory.Searched(found, live.ContainsKey);
                Ss.Known = memory.ToSave();
                lastSearch = Now;
            }
            Log.Write($"speakers: {groups.Count} here ({string.Join(", ", groups.Select(g => g.Name))})");
            SaveSoon();
        }
        catch (Exception e) { Log.Write("speakers: search: " + e); }
        finally { _ = Task.Run(Raise); } // when this search counts as over
    }

    /// <summary>Searches unless that was just done (the list opens).</summary>
    public void SearchIfOld(double maxAgeSeconds = 20)
    {
        if (Now - lastSearch > maxAgeSeconds) _ = Search();
    }

    // ------------------------------------------------------------------------------------------ choosing speakers

    /// <summary>Plays there and nowhere else. What plays now goes on until the new speaker can be heard.</summary>
    public void Play(string id) => Choose(id, only: true);

    /// <summary>Plays there too.</summary>
    public void Add(string id) => Choose(id, only: false);

    /// <summary>Stops playing there. When it was the last speaker, the sound is back on this PC.</summary>
    public void Remove(string id)
    {
        lock (gate) Drop(id);
        StopIfIdle();
        UpdateQuiet();
        Raise();
    }

    /// <summary>Back to this PC's own speakers or headphones.</summary>
    public void PlayHere() => Stop();

    void Choose(string id, bool only)
    {
        lock (gate)
        {
            Notice = null;
            problems.Remove(id);
            leaving.Remove(id); // tapped again on its way out
            bool there = chosen.ContainsKey(id);
            chosen[id] = groups.FirstOrDefault(g => g.Id == id)?.Name ?? chosen.GetValueOrDefault(id) ?? id;
            if (only)
                foreach (string other in chosen.Keys.Where(o => o != id).ToList())
                    // What can be heard goes on for now, the rest isn't wanted any more
                    if (!Heard(id) && Heard(other)) leaving[other] = id;
                    else Drop(other);
            if (there) id = "";
            else coming.Add(id);
        }
        Raise();
        if (id.Length > 0) Task.Run(() => Bring(id));
        else UpdateQuiet();
    }

    /// <summary>It plays, and its buffer has filled (lock held).</summary>
    bool Heard(string id) => live.TryGetValue(id, out var x) && x.State is SpeakerState.Playing or SpeakerState.Reconnecting && Now >= x.AudibleAt;

    /// <summary>Not chosen any more: stops playing there (lock held). The task ends when the speaker is free again.</summary>
    Task Drop(string id)
    {
        chosen.Remove(id);
        coming.Remove(id);
        leaving.Remove(id);
        // It was to replace others: they stay
        foreach (var (old, by) in leaving.ToList()) if (by == id) leaving.Remove(old);
        return live.Remove(id) ? session?.Remove(id) ?? Task.CompletedTask : Task.CompletedTask;
    }

    async Task Bring(string id)
    {
        try
        {
            await TakeFromPeer(id);
            lock (gate) if (!coming.Contains(id)) return; // changed their mind meanwhile
            Open();
            lock (gate)
            {
                if (!coming.Remove(id) || session == null) return;
                Join(id);
                Ss.Used[id] = DateTime.UtcNow;
            }
        }
        catch (Exception e)
        {
            Log.Write("speakers: " + e);
            lock (gate)
            {
                Drop(id);
                problems[id] = ("Couldn't play: " + e.Message, Now);
            }
        }
        finally { StopIfIdle(); }
        SaveSoon();
        UpdateQuiet();
        Raise();
    }

    /// <summary>The replaced speakers go once the new one can be heard (lock held).</summary>
    void LetGoOfReplaced()
    {
        foreach (var (old, by) in leaving.ToList())
            if (Heard(by)) Drop(old);
            else if (!chosen.ContainsKey(by)) leaving.Remove(old);
    }

    public void SetVolume(string id, int v)
    {
        v = Math.Clamp(v, 0, 100);
        if (SetVolumeElsewhere(id, v))
        {
            Raise();
            return;
        }
        lock (gate) Set(id, v);
        SaveSoon();
        ShowMaster();
        Raise();
    }

    public void SetDelay(string id, int ms)
    {
        ms = Math.Clamp(ms, 0, 8000);
        lock (gate)
        {
            if (ms == 0) Ss.DelaysMs.Remove(id); else Ss.DelaysMs[id] = ms;
            if (live.TryGetValue(id, out var x) && x.Output != null) x.Output.DelaySeconds = x.Output.MinDelaySeconds + ms / 1000.0;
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
            if (session != null && live.Remove(id))
            {
                session.Remove(id);
                Join(id);
            }
        }
        SaveSoon();
        UpdateQuiet();
        Raise();
    }

    public void SetEq(float[] gains)
    {
        Ss.Eq = gains.ToArray();
        feed?.Eq.Set(gains);
        SaveSoon();
    }

    public void SetAirPlayBuffer(int ms)
    {
        Ss.AirPlayBufferMs = Math.Clamp(ms, 250, 4000);
        SaveSoon();
    }

    /// <summary>Settings are saved a moment after the last change (a volume slider moves in many small steps).</summary>
    void SaveSoon()
    {
        saveSoon ??= new Timer(_ => s.Save(gate));
        try { saveSoon.Change(800, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    // ------------------------------------------------------------------------------------------ play / stop

    /// <summary>Gets everything ready that playing takes. Slow the first time (sound capture), so never under the lock.</summary>
    void Open()
    {
        lock (opening)
        {
            lock (gate) if (session != null) return;
            var n = new NetworkSession(new NetworkSessionOptions
            {
                Clock = () => LoopbackFeed.Now,
                AacEncoderFactory = MfAacEncoder.IsAvailable() ? () => new MfAacEncoder() : null,
                Identity = Identity(),
                LoadPairing = LoadPairing,
                SavePairing = SavePairing,
                AskPin = AskPin,
                MayAskPin = d => { lock (gate) return !live.Values.Any(x => x.Device.Id == d.Id && x.State == SpeakerState.Reconnecting); },
                Twin = d => { lock (gate) return TwinOf(d); },
                NeedsAirPlay1 = d => { lock (gate) return Ss.AirPlay1.Contains(d.Id); },
                NoteAirPlay1 = d => { lock (gate) Ss.AirPlay1.Add(d.Id); SaveSoon(); },
                Remote = OnRemote,
                SenderName = s.Name,
                AirPlayBufferSeconds = Ss.AirPlayBufferMs / 1000.0,
                HttpBind = parts.HttpBind,
                HttpPort = parts.HttpPort,
                PictureDue = () => feed is { } from ? lag.For(from.OutputId, from.Plays) : null,
                Log = m => Log.Write("speakers: " + m),
            });
            // The speakers get this PC's sound, or the test sound while they're being lined up.
            var f = parts.Sound(b => n.Write(test.Process(b)));
            f.AtOnce(() => n.Hurry, b => { if (!test.Active) n.WriteAtOnce(b); });
            f.Eq.Set(Ss.Eq);
            f.OutputChanged += _ => UpdateQuiet();
            var p = parts.Volume(s, SetMaster, ToggleMute);
            f.Start();
            lock (gate)
            {
                SyncText = null;
                hold.Reset();
                pinRefused.Clear();
                session = n;
                feed = f;
                pc = p;
                if (parts.Media) songs = new SongWatcher(OnSong);
                timer = new Timer(_ => Tick(), null, 500, 500);
            }
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        }
    }

    /// <summary>Ends playing when nothing is left that needs it.</summary>
    void StopIfIdle()
    {
        lock (gate) if (session == null || chosen.Count > 0 || listening || feed?.Recorder != null) return;
        Stop(Notice);
    }

    public void Stop(string? why = null) => _ = Stop(why, wait: false);

    /// <param name="wait">Quitting: wait until the speakers are told and this PC has its volume back.</param>
    /// <returns>Ends when the speakers are free again.</returns>
    Task Stop(string? why, bool wait)
    {
        NetworkSession? n;
        ISoundSource? f;
        PcVolume? p;
        lock (gate)
        {
            Notice = why;
            chosen.Clear();
            coming.Clear();
            leaving.Clear();
            pausing = false;
            listening = false;
            n = session;
            f = feed;
            p = pc;
            session = null;
            feed = null;
            pc = null;
            timer?.Dispose();
            timer = null;
            songs?.Dispose();
            songs = null;
            live.Clear();
            syncCancel?.Cancel();
            // Streaming ended while the music was held for missing speakers: it stays paused.
            hold.Reset();
            if (n != null) pauser.Forget();
            // At once, before anything new can start: a speaker is told to stop before it's told to play again
            n?.Close();
        }
        if (n == null)
        {
            Raise();
            return Task.CompletedTask;
        }
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        UpdateQuiet(); // the volume keys are Windows' again
        var restored = p?.Release();
        var rec = f?.Recorder;
        if (rec != null) Notice ??= $"Recording saved: {rec.Path}";
        // Receivers get their TEARDOWN / stop in the background (up to 3 s).
        var told = Task.Run(() =>
        {
            f?.Dispose();
            try { n.Dispose(); } catch (Exception e) { Log.Write("speakers: stop: " + e.Message); }
        });
        if (wait) Task.WaitAll([told, restored ?? Task.CompletedTask], TimeSpan.FromSeconds(4));
        Log.Write("speakers: stopped" + (why != null ? ": " + why : ""));
        Raise();
        return told;
    }

    /// <summary>Lets a browser or VLC on this network listen to this PC. It ends with SoundBeam, or when it's switched off.</summary>
    public void SetListen(bool on) => Task.Run(() =>
    {
        try
        {
            if (on) Open();
            lock (gate)
            {
                listening = on && session != null;
                if (listening) _ = session!.HttpPort; // a browser can connect right away
            }
        }
        catch (Exception e) { Notice = "Can't share the sound: " + e.Message; }
        StopIfIdle();
        Raise();
    });

    public bool Listening { get { lock (gate) return listening; } }

    /// <summary>Records what this PC plays to a WAV file in Music\SoundBeam, or stops doing that.</summary>
    public void ToggleRecording() => Task.Run(() =>
    {
        try
        {
            if (feed?.Recorder is { } r)
            {
                if (feed is { } was) was.Recorder = null;
                r.Dispose();
                Notice = $"Recording saved: {r.Path}";
            }
            else
            {
                Open();
                if (feed is { } f) f.Recorder = WavRecorder.CreateInMusic();
                Notice = null;
            }
        }
        catch (Exception e) { Notice = "Can't record: " + e.Message; }
        StopIfIdle();
        Raise();
    });

    /// <summary>Connects a chosen speaker (lock held).</summary>
    void Join(string id)
    {
        if (session == null || live.ContainsKey(id)) return;
        var g = groups.FirstOrDefault(x => x.Id == id) ?? throw new IOException("it isn't on this network");
        var x = new Speaker(id, g.Choose(Ss.Via.GetValueOrDefault(id)));
        live[id] = x;
        Log.Write($"speakers: playing on {g.Name}");
        Connect(x);
    }

    void Connect(Speaker x)
    {
        var o = session!.Add(x.Id, x.Device, VolumeFor(x.Id), DelayMsFor(x.Id) / 1000.0);
        x.Output = o;
        if (x.VolumeChosen) o.Volume = VolumeFor(x.Id);
        x.VolumeChosen = false;
        o.VolumeReported += OnVolumeReported;
        o.StateChanged += OnOutputState;
        // It may have changed before the handler was attached; look again outside the caller's lock.
        Task.Run(() => OnOutputState(o));
    }

    string NameFor(string id)
    {
        lock (gate) return groups.FirstOrDefault(g => g.Id == id)?.Name ?? chosen.GetValueOrDefault(id) ?? live.GetValueOrDefault(id)?.Device.Name ?? id;
    }

    /// <summary>For the tests: where a speaker sends its buttons.</summary>
    internal int RemotePort { get { lock (gate) return session?.RemotePort ?? 0; } }

    /// <summary>For the made-up pictures (<see cref="SoundBeam.Demo"/>): a list of speakers, some of them in a made-up state.</summary>
    internal void Demo(List<NetDevice> devices, IEnumerable<(string Id, SpeakerState State, string? Problem)> states)
    {
        lock (gate)
        {
            memory.Found(devices);
            lastSearch = double.PositiveInfinity;
            foreach (var (id, state, problem) in states)
            {
                chosen[id] = groups.First(g => g.Id == id).Name;
                live[id] = new Speaker(id, groups.First(g => g.Id == id).Options[0]) { State = state, Problem = problem, AudibleAt = 0 };
            }
        }
    }

    public void Dispose()
    {
        lock (gate) watching = 0;
        UpdateWatches();
        Stop(null, wait: true);
        saveSoon?.Dispose();
        s.Save(gate);
    }
}
