using System.Net;
using System.Text.Json.Nodes;

namespace SoundBeam;

public sealed class Peer
{
    public required string Id;
    public string Name = "";
    public string Plat = "";
    public IPEndPoint? Lan;
    public Dictionary<string, (string name, bool connected)> Headsets = new();
    public bool Playing;
    public DateTime LastWifi = DateTime.MinValue, LastBluetooth = DateTime.MinValue, LastInternet = DateTime.MinValue;
    /// <summary>How long a path counts as working after a hello: from the device's own hello interval ("li"/"ri").</summary>
    public TimeSpan WifiWindow = TimeSpan.FromSeconds(8), InternetWindow = TimeSpan.FromSeconds(75);
    public bool Has(string mac) => Headsets.TryGetValue(mac, out var h) && h.connected;

    /// <summary>Hellos come every 2 s on Wi-Fi, 5 s on Bluetooth and 30 s through the internet relay.</summary>
    public bool Fresh(Via v) => v switch
    {
        Via.Wifi => DateTime.UtcNow - LastWifi < WifiWindow,
        Via.Bluetooth => DateTime.UtcNow - LastBluetooth < TimeSpan.FromSeconds(16),
        // Heard through the relay lately, or (nearby, so no relay messages needed) both of us are connected to it.
        _ => DateTime.UtcNow - LastInternet < InternetWindow || (RelayOnline && NetUp && (Fresh(Via.Bluetooth) || Fresh(Via.Wifi))),
    };
    public bool Online => Fresh(Via.Wifi) || Fresh(Via.Bluetooth) || Fresh(Via.Internet);
    /// <summary>The device says it's connected to the relay (its last hello or beacon).</summary>
    public bool NetUp;
    /// <summary>Paths switched off in SoundBeam on that device (from its hello).</summary>
    public bool WifiOff, InternetOff, BluetoothOff;
    /// <summary>Our own relay connection is up.</summary>
    public static volatile bool RelayOnline;
    /// <summary>Neither Bluetooth nor Wi-Fi reaches it: messages have to go through the relay.</summary>
    public bool NeedsRelay => !Fresh(Via.Bluetooth) && !Fresh(Via.Wifi);
    public string PathName => Best switch { Via.Wifi => "Wi-Fi", Via.Bluetooth => "Bluetooth", _ => "Internet" };
    /// <summary>
    /// The main path that currently reaches this device: Bluetooth first (like Apple devices: works without any
    /// network and only between devices that are actually near each other), then Wi-Fi, then the internet relay.
    /// Messages still go on every path at once; this only picks waits and labels.
    /// </summary>
    public Via Best => Fresh(Via.Bluetooth) ? Via.Bluetooth : Fresh(Via.Wifi) ? Via.Wifi : Via.Internet;
    /// <summary>"Bluetooth ✓  Wi-Fi ✓  Internet ✗" style list of which ways reach this device right now.</summary>
    public IEnumerable<(string name, bool ok)> Paths => [("Bluetooth", Fresh(Via.Bluetooth)), ("Wi-Fi", Fresh(Via.Wifi)), ("Internet", Fresh(Via.Internet))];
    public bool Call;
}

/// <summary>
/// What the window and the pop-up show of headphone switching, and what they can ask of it: the <see cref="Hub"/>, or
/// made-up devices for screenshots.
/// </summary>
public interface IHandoff
{
    IReadOnlyList<Headset> LocalHeadsets { get; }
    Headset? Selected { get; }
    /// <summary>Every device met with this pair code, reachable right now or not.</summary>
    IReadOnlyList<Peer> AllPeers { get; }
    Peer? OwnerOf(string mac);
    bool Busy { get; }
    string Status { get; }
    bool PlayingHere { get; }
    string BluetoothState { get; }
    string BluetoothCapabilities { get; }
    string InternetState { get; }
    DateTime RelayBlockedUntil { get; }
    /// <summary>Settings changed (name, headphones, auto): tell the others and redraw.</summary>
    void Touch();
    /// <summary>Bluetooth / Wi-Fi / internet switches changed.</summary>
    void PathsChanged();
    void CodeChanged();
    Task Request(bool force, bool auto = false, bool call = false);
    Task Release();
}

/// <summary>
/// The handoff logic. A device that wants the headphones asks the device that has them to pause and let go,
/// then connects them itself. Headphones with native multipoint stay connected to both; only the pause happens.
/// </summary>
public sealed class Hub : IDisposable, IHandoff
{
    readonly Settings s;
    readonly Net net;
    readonly object gate = new();
    readonly Dictionary<string, Peer> peers = new();
    readonly Dictionary<string, TaskCompletionSource<string>> pending = new();
    List<Headset> local = new();
    readonly bool[] loud = new bool[8];
    int loudIdx;
    DateTime lastLoud = DateTime.MinValue, suppressUntil = DateTime.MinValue, lastFreeTry = DateTime.MinValue, lastQuiet = DateTime.MinValue, lostAt = DateTime.MinValue;
    bool working;
    (string mac, DateTime at) busyFor = ("", DateTime.MinValue);
    readonly System.Threading.Timer timer;
    readonly Dictionary<string, string?> handledWants = new();
    int ticks;
    // Power: check often only while something is going on (sound, a call, a switch); otherwise rarely.
    DateTime boostUntil = DateTime.UtcNow.AddSeconds(30), lastList = DateTime.MinValue, lastHello = DateTime.MinValue;
    bool wasActive = true;
    bool Active => PlayingHere || InCall || working || DateTime.UtcNow - lastLoud < TimeSpan.FromSeconds(15) || DateTime.UtcNow < boostUntil;
    void Boost(int seconds = 15) { var u = DateTime.UtcNow.AddSeconds(seconds); if (u > boostUntil) boostUntil = u; Pace(true); }
    /// <summary>The sound level is looked at 4 times a second while something is going on, once a second otherwise.</summary>
    int period;
    /// <summary>Sound while idle: look closely for a moment (without counting as active) to see if it keeps going.</summary>
    DateTime lookUntil = DateTime.MinValue;
    void Pace(bool fast)
    {
        int ms = fast ? 250 : 1000;
        if (Interlocked.Exchange(ref period, ms) != ms) timer?.Change(fast ? 0 : ms, ms);
    }
    /// <summary>Seconds between our hellos on Wi-Fi and through the internet relay (sent along so others can judge).</summary>
    /// <remarks>The relay interval only applies while some device is reachable through nothing else.</remarks>
    (int lan, int relay) HelloIntervals => Active ? (2, 300) : (10, 600);

    public event Action? Changed;
    /// <summary>title, text, ok (true = it worked, false = it didn't, null = info), action when clicked (may be null)</summary>
    public event Action<string, string, bool?, Action?>? Notify;
    public string Status { get; private set; } = "Starting…";
    public bool Busy => working && !quietTry;
    // Headphones nobody has (off, in the case, away): no polling. Switched-on headphones reconnect to their last
    // device by themselves, and then the normal handoff takes over. SoundBeam only makes one invisible try when sound
    // starts here after 30 s of silence, or when the headphones themselves are heard over Bluetooth LE (like AirPods
    // announcing they're out of the case) while sound plays here.
    volatile bool quietTry;
    // The last time play was pressed here (Windows tells us when a media app starts playing). Every new play is a
    // reason to take the headphones, however soon after the last switch, and gets one automatic try.
    long playStartTicks = DateTime.MinValue.Ticks;
    DateTime PlayStart => new(Interlocked.Read(ref playStartTicks), DateTimeKind.Utc);
    DateTime lastAutoTry = DateTime.MinValue;
    int inTick;
    bool wasPlaying;
    DateTime soundStart = DateTime.MinValue, lastLoudBefore = DateTime.MinValue, headsetHeardAt = DateTime.MinValue, lastHeardLog = DateTime.MinValue;
    /// <summary>Settings changed (name, headphones, auto): tell the others and redraw.</summary>
    public void Touch() { SendHello(true); UpdateStatus(); Changed?.Invoke(); }

    public Hub(Settings settings)
    {
        s = settings;
        net = new Net(s);
        net.Received += OnMessage;
        net.LocalMacs = () => LocalHeadsets.Select(h => h.Mac).ToList();
        net.RelayNeeded = () => { var all = AllPeers; return all.Count == 0 || all.Any(p => p.NeedsRelay); };
        net.Relay.StateChanged += OnRelayState;
        net.PathUp += () => SendHello(true);
        net.NetworkChanged += () =>
        {
            // Lost the local network: nothing is reachable over Wi-Fi any more, show it now (not 8 s later).
            if (!net.LanUp) lock (gate) foreach (var p in peers.Values) p.LastWifi = DateTime.MinValue;
            SendHello(true);
            Changed?.Invoke();
        };
        net.Ble.StateChanged += () => Changed?.Invoke();
        net.Ble.AddressHeard += OnHeadsetHeard;
        // A media app saying "playing" lets the switch start after ~0.5 s of sound instead of ~1.5 s.
        Media.PlaybackStarted += () =>
        {
            Interlocked.Exchange(ref playStartTicks, DateTime.UtcNow.Ticks); Boost();
            // For the log: whether sound is actually coming out (it isn't while the headphones play another device).
            _ = Task.Delay(1500).ContinueWith(_ => Log.Write($"media: sound level {BtAudio.DefaultOutputPeak():0.000} 1.5 s after play"));
        };
        _ = Media.Watch();
        period = 250; // starts active (boostUntil): everything gets looked at once right away
        timer = new System.Threading.Timer(_ => Tick(), null, 0, period);
    }

    public void CodeChanged() { net.ApplySettings(); lock (gate) peers.Clear(); s.KnownPeers.Clear(); s.Save(); Changed?.Invoke(); }
    /// <summary>Bluetooth / internet switches changed.</summary>
    public void PathsChanged() { net.ApplySettings(); SendHello(true); Changed?.Invoke(); }
    public string BluetoothCapabilities => net.Ble.Capabilities;
    public string InternetState => net.Relay.BlockedUntil > DateTime.UtcNow ? "Limit" : net.Relay.State;
    public DateTime RelayBlockedUntil => net.Relay.BlockedUntil;
    public string BluetoothState => net.Ble.State;

    public IReadOnlyList<Headset> LocalHeadsets { get { lock (gate) return local.ToList(); } }
    public IReadOnlyList<Peer> Peers { get { lock (gate) return peers.Values.Where(p => p.Online && p.Name != "").ToList(); } }
    /// <summary>Every device met with this pair code, reachable right now or not (for the device lists).</summary>
    public IReadOnlyList<Peer> AllPeers
    {
        get
        {
            lock (gate)
            {
                var list = peers.Values.Where(p => p.Name != "").ToList();
                foreach (var (id, k) in s.KnownPeers)
                    if (!peers.ContainsKey(id)) list.Add(new Peer { Id = id, Name = k.Name, Plat = k.Plat });
                return list.OrderByDescending(p => p.Online).ThenBy(p => p.Name).ToList();
            }
        }
    }
    /// <summary>A call on this PC (an app has the microphone open).</summary>
    public bool InCall { get; private set; }
    /// <remarks>Sound that goes to network speakers doesn't count: the headphones shouldn't come to this PC for it.</remarks>
    public bool PlayingHere => (DateTime.UtcNow - lastLoud < TimeSpan.FromSeconds(3) || Media.Playing) && Speakers.SpeakerEngine.Current?.SoundOnSpeakers != true;

    public Headset? Selected
    {
        get
        {
            lock (gate)
            {
                var h = local.FirstOrDefault(x => x.Mac == s.HeadsetMac);
                if (h != null) return h;
                // No choice yet: prefer headphones the other devices also know.
                return local.FirstOrDefault(x => peers.Values.Any(p => p.Headsets.ContainsKey(x.Mac))) ?? local.FirstOrDefault();
            }
        }
    }

    public Peer? OwnerOf(string mac) => Peers.FirstOrDefault(p => p.Has(mac));

    void Tick()
    {
        // The timer doesn't wait for a slow tick (audio and Bluetooth queries can take a moment): never run two at once.
        if (Interlocked.Exchange(ref inTick, 1) == 1) return;
        try
        {
            ticks++;
            // ~2 s window of output level: "playing" means sound most of that time, so notification blips don't count.
            bool soundNow = BtAudio.DefaultOutputPeak() > 0.004f;
            loud[loudIdx++ % loud.Length] = soundNow;
            if (soundNow && period != 250) lookUntil = DateTime.UtcNow.AddSeconds(3);
            // Sound for most of the window, or (faster) a media app says it's playing and sound has come out for ~0.5 s.
            // The level check stays so a muted or silent "playing" tab doesn't pull the headphones over.
            int n = loudIdx;
            bool sustained = loud.Count(x => x) >= 6 || (Media.Playing && loud[(n - 1 + loud.Length) % loud.Length] && loud[(n - 2 + loud.Length) % loud.Length]);
            // Sound after a 2 s gap is a new start (apps Windows can't tell us about, like some games and players).
            if (sustained && DateTime.UtcNow - lastLoud > TimeSpan.FromSeconds(2)) { lastLoudBefore = lastLoud; soundStart = DateTime.UtcNow; lastLoud = soundStart; UpdateWatch(); }
            if (sustained) lastLoud = DateTime.UtcNow; else lastQuiet = DateTime.UtcNow;
            // Tell the others straight away when playing here starts or stops.
            bool playingNow = PlayingHere;
            if (playingNow != wasPlaying) { wasPlaying = playingNow; SendHello(true); }

            var act = Active;
            Pace(act || DateTime.UtcNow < lookUntil);
            if (act != wasActive)
            {
                wasActive = act;
                Log.Write(act ? "power: active" : "power: idle");
                SendHello(true); // tells the others our new hello interval
            }
            if (DateTime.UtcNow - lastList >= TimeSpan.FromSeconds(act ? 1 : 4))
            {
                lastList = DateTime.UtcNow;
                // A call starting here takes the headphones, even from a device that's playing (but not from one on a call).
                var mic = Calls.MicInUseBy();
                bool callNow = mic != null;
                if (callNow != InCall)
                {
                    InCall = callNow;
                    Log.Write(callNow ? $"call: microphone in use by {mic}" : "call: ended");
                    SendHello(true);
                    if (callNow && s.Auto && Selected is { Connected: false }) _ = Request(force: true, call: true);
                }
                var now = BtAudio.List();
                bool changed;
                lock (gate)
                {
                    changed = !now.Select(h => (h.Mac, h.Connected)).SequenceEqual(local.Select(h => (h.Mac, h.Connected)));
                    local = now;
                }
                if (changed) Boost();
                UpdateWatch();
                if (changed || DateTime.UtcNow - lastHello >= TimeSpan.FromSeconds(HelloIntervals.lan)) SendHello(changed);
                if (changed) Changed?.Invoke();
                UpdateStatus();
            }
            // An app that just pressed play counts even if no sound level shows yet: with dual-connected headphones
            // busy playing another device, Windows' audio to them is held back, so the meter reads silence.
            bool justPressedPlay = Media.Playing && DateTime.UtcNow - PlayStart < TimeSpan.FromSeconds(10);
            if (sustained || justPressedPlay) AutoSwitch();
        }
        catch (Exception e) { Log.Write("tick: " + e); }
        finally { Volatile.Write(ref inTick, 0); }
    }

    /// <summary>Our headphones' own Bluetooth LE advert (many buds send one when out of the case).</summary>
    void OnHeadsetHeard(ulong addr)
    {
        var now = DateTime.UtcNow;
        headsetHeardAt = now;
        var mac = addr.ToString("X12");
        if (s.AnnouncingHeadsets.Add(mac))
        {
            s.Save();
            Log.Write($"headphones {mac} announce themselves over Bluetooth LE: from now on SoundBeam waits for that instead of trying blindly");
        }
        else if (now - lastHeardLog > TimeSpan.FromMinutes(30)) { lastHeardLog = now; Log.Write($"headphones heard over Bluetooth LE ({mac})"); }
    }

    /// <summary>
    /// Listen for the headphones' own adverts only while it could lead somewhere: nobody has them and sound is
    /// playing here. Otherwise the unfiltered listener is off and the Bluetooth stack only passes SoundBeam adverts.
    /// </summary>
    void UpdateWatch()
    {
        var free = LocalHeadsets.Where(h => !h.Connected && OwnerOf(h.Mac) == null && h.Mac == Selected?.Mac && DateTime.UtcNow - lastLoud < TimeSpan.FromSeconds(20))
            .Select(h => ulong.TryParse(h.Mac, System.Globalization.NumberStyles.HexNumber, null, out var a) ? a : 0).Where(a => a != 0).ToArray();
        net.Ble.WatchAddrs = s.Auto ? free : [];
    }

    void UpdateStatus()
    {
        var h = Selected;
        string st;
        if (h == null) st = "No Bluetooth headphones or speaker paired with this PC";
        else if (h.Connected) st = $"{h.Name}: connected here";
        else if (OwnerOf(h.Mac) is { } o) st = $"{h.Name}: on {o.Name}";
        else st = $"{h.Name}: not connected";
        if (st != Status) { Status = st; Changed?.Invoke(); }
    }

    void AutoSwitch()
    {
        if (!s.Auto || working || DateTime.UtcNow < suppressUntil) return;
        // This PC's sound plays on network speakers: nothing for the headphones here
        if (Speakers.SpeakerEngine.Current?.SoundOnSpeakers == true) return;
        var h = Selected;
        if (h == null) return;
        var start = PlayStart > soundStart ? PlayStart : soundStart;
        // We gave them away (or were paused for another device) and our sound never stopped: something here can't
        // be paused. Don't pull them back until it stops, or until play is pressed here again.
        bool unpausable = lostAt > lastQuiet && start < lostAt;
        if (h.Connected)
        {
            // Dual-connected (multipoint) headphones are connected here and there, and play whichever device sends
            // sound. Pause the others on every new play here, so the headphones follow the newest sound like AirPods.
            var other = Peers.FirstOrDefault(p => p.Has(h.Mac));
            if (other == null || start <= lastAutoTry || unpausable) return;
            lastAutoTry = DateTime.UtcNow;
            Log.Write($"auto: sound playing here, {h.Name} are also connected to {other.Name}: pausing it");
            _ = Request(force: false, auto: true);
            return;
        }
        var owner = OwnerOf(h.Mac);
        if (owner == null)
        {
            // Free headphones: one quiet try per new listening session, or when they announce themselves. Never a loop.
            var now = DateTime.UtcNow;
            // Headphones known to announce themselves: wait for that (no blind tries at all). Others: one try per new sound.
            bool announces = s.AnnouncingHeadsets.Contains(h.Mac);
            bool freshSound = !announces && soundStart - lastLoudBefore > TimeSpan.FromSeconds(30) && now - soundStart < TimeSpan.FromSeconds(10) && lastFreeTry < soundStart;
            bool heard = now - headsetHeardAt < TimeSpan.FromSeconds(15) && now - lastFreeTry > TimeSpan.FromSeconds(30);
            if (!freshSound && !heard) return;
            lastFreeTry = now;
        }
        else
        {
            // One automatic try per new play: a switch that didn't work or was refused (a call there) isn't
            // repeated until play is pressed here again (or that device says it's free).
            if (unpausable || start <= lastAutoTry) return;
            lastAutoTry = DateTime.UtcNow;
        }
        Log.Write(owner == null ? $"auto: sound playing here, quiet try for {h.Name} (nobody has them)" : $"auto: sound playing here, taking {h.Name}");
        // Like AirPods: the device that starts playing gets the headphones, even from one that's playing too.
        _ = Request(force: owner != null, auto: true);
    }

    /// <summary>Bring the selected headphones to this PC.</summary>
    public async Task Request(bool force, bool auto = false, bool call = false)
    {
        var h = Selected;
        if (h == null) { Notify?.Invoke("No headphones or speaker", "Pair your headphones or speaker with this PC in Bluetooth settings first.", false, null); return; }
        lock (gate) { if (working) return; working = true; }
        try
        {
            if (h.Connected)
            {
                // Dual-connected (multipoint) headphones, already connected here: ask the others to pause. The same
                // request repeats (each device handles it once) until one answers or none is playing, in case a
                // Bluetooth message was missed. Nothing to show meanwhile: the headphones are here already.
                quietTry = true;
                var mid = Beacon.NewRequestId();
                var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) pending[mid] = answer;
                try
                {
                    for (int i = 0; i < 4 && !answer.Task.IsCompleted; i++)
                    {
                        if (i > 0) Log.Write("multipoint: no answer yet, asking again");
                        net.Broadcast(new JsonObject { ["type"] = "want", ["h"] = h.Mac, ["connected"] = true, ["force"] = force, ["auto"] = auto, ["id"] = mid });
                        await Task.WhenAny(answer.Task, Task.Delay(1500));
                        if (!Peers.Any(p => p.Has(h.Mac) && p.Playing)) break;
                    }
                }
                finally { lock (gate) pending.Remove(mid); }
                return;
            }
            var owners = Peers.Where(p => p.Has(h.Mac)).ToList();
            foreach (var o in owners)
            {
                var id = Beacon.NewRequestId();
                var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock (gate) pending[id] = tcs;
                var msg = new JsonObject { ["type"] = "want", ["h"] = h.Mac, ["force"] = force, ["auto"] = auto, ["call"] = call, ["id"] = id };
                SetStatus($"Asking {o.Name} for {h.Name}…");
                for (int i = 0; i < 3 && !tcs.Task.IsCompleted; i++)
                {
                    net.Send((JsonObject)msg.DeepClone(), o);
                    // Over the internet relay a reply takes a second or two longer.
                    var wait = o.Best == Via.Internet ? (i == 2 ? 8000 : 2500) : (i == 2 ? 6000 : 700);
                    await Task.WhenAny(tcs.Task, Task.Delay(wait));
                }
                lock (gate) pending.Remove(id);
                if (tcs.Task.IsCompleted && tcs.Task.Result == "busy")
                {
                    busyFor = (h.Mac, DateTime.UtcNow);
                    Notify?.Invoke(auto || call ? $"{o.Name} is on a call" : $"{h.Name} are playing on {o.Name}",
                        auto || call ? $"{h.Name} stay there until it ends. Click to take them now." : "Click to move them here anyway.", null, () => _ = Request(force: true));
                    return;
                }
            }
            // An automatic try for headphones nobody has (maybe off, away or in the case) is one invisible attempt.
            bool quiet = !force && owners.Count == 0;
            quietTry = quiet && auto;
            if (!quietTry) SetStatus($"Connecting {h.Name}…");
            // An automatic switch says nothing when it works (the tray icon shows it); a click gets a confirmation.
            // Every switch says how it went, briefly. Only the quiet retries for headphones nobody has stay silent.
            bool ok = await ConnectLocal(h.Mac, attempts: quiet ? 1 : 3);
            if (quietTry && !ok) Log.Write($"auto: {h.Name} didn't answer (off or away?); not trying again until sound starts anew or they're heard");
            if (ok)
                Notify?.Invoke($"{h.Name} switched to this PC", owners.Count > 0 ? $"From {owners[0].Name}" : "Connected", true, null);
            else if (!quiet) Notify?.Invoke($"Couldn't switch {h.Name} to this PC", owners.Count == 0
                ? "Make sure they're out of the case and not in use by a device without SoundBeam."
                : "They didn't connect. Click to try again.", false, () => _ = Request(force: true));
        }
        catch (Exception e) { Log.Write("request: " + e); }
        finally { lock (gate) { working = false; quietTry = false; } UpdateStatus(); }
    }

    /// <summary>Let go of the selected headphones (so another device can take them).</summary>
    public async Task Release()
    {
        var h = Selected;
        if (h == null || !h.Connected) return;
        await DisconnectLocal(h.Mac);
    }

    async Task<bool> ConnectLocal(string mac, int attempts = 3)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            if (Find(mac) == null) return false;
            if (await BtAudio.ConnectAsync(mac, deep: attempt > 0)) { RefreshNow(); return true; }
        }
        RefreshNow();
        return false;
    }

    async Task<bool> DisconnectLocal(string mac)
    {
        // No automatic grab while letting go (our sound fades out meanwhile), and only its tail afterwards: a new
        // play here takes them back.
        lostAt = DateTime.UtcNow;
        suppressUntil = DateTime.MaxValue;
        try
        {
            await Media.PauseAll();
            bool ok = await BtAudio.DisconnectAsync(mac);
            RefreshNow();
            return ok;
        }
        finally { suppressUntil = DateTime.UtcNow.AddSeconds(3); }
    }

    static Headset? Find(string mac) => BtAudio.List().FirstOrDefault(x => x.Mac == mac);

    void RefreshNow()
    {
        lock (gate) local = BtAudio.List();
        SendHello(true);
        Changed?.Invoke();
    }

    void SetStatus(string st) { Status = st; Changed?.Invoke(); }

    bool relayOnline;
    void OnRelayState()
    {
        bool on = net.Relay.State == "Online";
        if (on != relayOnline)
        {
            relayOnline = on;
            Peer.RelayOnline = on;
            // Our relay connection dropped: no device is reachable through the internet until it's back.
            if (!on) lock (gate) foreach (var p in peers.Values) p.LastInternet = DateTime.MinValue;
            SendHello(true); // tells nearby devices (beacon) right away
        }
        Changed?.Invoke();
    }

    readonly Dictionary<(string, Via), DateTime> lastReply = new();

    void SendHello(bool changed = false)
    {
        var hs = new JsonArray();
        foreach (var h in LocalHeadsets) hs.Add(new JsonObject { ["h"] = h.Mac, ["n"] = h.Name, ["c"] = h.Connected });
        lastHello = DateTime.UtcNow;
        net.Hello(HelloMsg(hs), changed, HelloIntervals.relay, Active);
    }

    JsonObject HelloMsg(JsonArray hs) => new()
    {
        ["type"] = "hello", ["name"] = s.Name, ["plat"] = "windows", ["playing"] = PlayingHere, ["call"] = InCall, ["hs"] = hs,
        // Which backup paths work here, so other devices can show a ✗ straight away when one goes.
        ["lan"] = net.LanUp, ["net"] = net.Relay.State == "Online",
        ["li"] = HelloIntervals.lan, ["ri"] = HelloIntervals.relay,
        // Which paths are switched off here on purpose (shown as "off" rather than as a failure on the other side).
        ["uw"] = s.UseWifi, ["ui"] = s.UseInternet, ["ub"] = s.UseBluetooth,
    };

    void OnMessage(JsonObject m, Via via, IPEndPoint? from)
    {
        var type = (string?)m["type"];
        var id = (string)m["from"]!;
        Peer p;
        lock (gate)
        {
            if (!peers.TryGetValue(id, out p!)) peers[id] = p = new Peer { Id = id };
            var now = DateTime.UtcNow;
            // A device that just showed up on Wi-Fi or the internet: answer on that path at once, so it sees us
            // too without waiting for our next scheduled hello (30 s on the internet).
            if (type == "hello" && via != Via.Bluetooth && !p.Fresh(via) && (!lastReply.TryGetValue((id, via), out var lr) || now - lr > TimeSpan.FromSeconds(10)))
            {
                lastReply[(id, via)] = now;
                var hs0 = new JsonArray();
                foreach (var h in local) hs0.Add(new JsonObject { ["h"] = h.Mac, ["n"] = h.Name, ["c"] = h.Connected });
                var reply = HelloMsg(hs0);
                var to = p;
                _ = Task.Run(() => net.HelloVia(reply, to, via));
            }
            switch (via)
            {
                case Via.Wifi: p.LastWifi = now; p.Lan = from; break;
                case Via.Bluetooth: p.LastBluetooth = now; break;
                default: p.LastInternet = now; break;
            }
        }
        if (m["dup"] != null) return; // same message by another path: only its path mattered
        if (type != "hello") Boost(); // a handoff is going on: be quick
        if ((long?)m["li"] is { } li) p.WifiWindow = TimeSpan.FromMilliseconds(Math.Max(8_000, li * 2_500 + 2_000));
        if ((long?)m["ri"] is { } ri) p.InternetWindow = TimeSpan.FromMilliseconds(Math.Max(75_000, ri * 2_500));
        if (type == "hello")
            lock (gate)
            {
                // The device says it has lost its network or relay connection: that path is down now.
                if ((bool?)m["lan"] == false) p.LastWifi = DateTime.MinValue;
                if ((bool?)m["net"] == false) p.LastInternet = DateTime.MinValue;
                if (m["net"] is { } nu) p.NetUp = (bool)nu;
                if (m["uw"] is { } uw) p.WifiOff = !(bool)uw;
                if (m["ui"] is { } ui) p.InternetOff = !(bool)ui;
                if (m["ub"] is { } ub) p.BluetoothOff = !(bool)ub;
            }
        switch (type)
        {
            case "hello" when (bool?)m["partial"] == true:
                // A Bluetooth beacon: just the state, no names or lists.
                if (p.Name == "" && s.KnownPeers.TryGetValue(p.Id, out var kp)) { p.Name = kp.Name; p.Plat = kp.Plat; }
                if (p.Name == "") p.Name = "Nearby device";
                p.Playing = (bool?)m["playing"] ?? false;
                p.Call = (bool?)m["call"] ?? false;
                var hc = (string?)m["hc"];
                lock (gate)
                {
                    var hs2 = p.Headsets.ToDictionary(kv => kv.Key, kv => (kv.Value.name, false));
                    if (hc != null) hs2[hc] = (hs2.TryGetValue(hc, out var o) ? o.Item1 : LocalHeadsets.FirstOrDefault(x => x.Mac == hc)?.Name ?? "", true);
                    p.Headsets = hs2;
                }
                UpdateStatus();
                Changed?.Invoke();
                break;
            case "hello":
                bool isNew = p.Name == "" || p.Name == "Nearby device";
                p.Name = (string?)m["name"] ?? "Device";
                p.Plat = (string?)m["plat"] ?? "";
                p.Playing = (bool?)m["playing"] ?? false;
                p.Call = (bool?)m["call"] ?? false;
                if (!s.KnownPeers.TryGetValue(p.Id, out var known) || known.Name != p.Name || known.Plat != p.Plat)
                {
                    // An older entry with the same name and platform that isn't online is the same device set up again
                    // (reinstalled, or moved from SoundBeam to SoundBeam): forget it, or it lingers as one that can't be reached.
                    lock (gate)
                        foreach (var old in s.KnownPeers.Where(kv => kv.Key != p.Id && kv.Value.Name == p.Name && kv.Value.Plat == p.Plat
                                     && !(peers.TryGetValue(kv.Key, out var op) && op.Online)).Select(kv => kv.Key).ToList())
                        {
                            s.KnownPeers.Remove(old);
                            peers.Remove(old);
                        }
                    s.KnownPeers[p.Id] = new KnownPeer { Name = p.Name, Plat = p.Plat };
                    s.Save();
                }
                var hs = new Dictionary<string, (string, bool)>();
                if (m["hs"] is JsonArray arr)
                    foreach (var n in arr.OfType<JsonObject>())
                        hs[((string?)n["h"] ?? "").ToUpperInvariant()] = ((string?)n["n"] ?? "", (bool?)n["c"] ?? false);
                lock (gate) p.Headsets = hs;
                if (isNew) { Log.Write($"peer {p.Name} ({p.Plat}) via {via}"); SendHello(true); }
                UpdateStatus();
                Changed?.Invoke();
                break;
            case "want":
                _ = OnWant(m, p);
                break;
            case "freed":
                // The other device gave the headphones up after saying it was busy: take them now.
                var fm = ((string?)m["h"] ?? "").ToUpperInvariant();
                if (busyFor.mac == fm && DateTime.UtcNow - busyFor.at < TimeSpan.FromMinutes(2))
                {
                    busyFor = ("", DateTime.MinValue);
                    _ = Request(force: true);
                }
                break;
            case "released" or "busy":
                var rid = (string?)m["id"] ?? "";
                TaskCompletionSource<string>? tcs;
                lock (gate) pending.TryGetValue(rid, out tcs);
                tcs?.TrySetResult(type);
                break;
        }
    }

    async Task OnWant(JsonObject m, Peer p)
    {
        var mac = ((string?)m["h"] ?? "").ToUpperInvariant();
        var reqId = (string?)m["id"] ?? "";
        bool force = (bool?)m["force"] ?? false, call = (bool?)m["call"] ?? false;
        // The asker repeats a request until it hears back: handle it once, and just answer the repeats.
        lock (handledWants)
        {
            if (handledWants.TryGetValue(reqId, out var answer))
            {
                if (answer != null) net.Send(new JsonObject { ["type"] = answer, ["h"] = mac, ["id"] = reqId }, p);
                return;
            }
            handledWants[reqId] = null;
            if (handledWants.Count > 200) handledWants.Clear();
        }
        void Answered(string a) { lock (handledWants) handledWants[reqId] = a; }
        var h = Find(mac);
        if (h == null || !h.Connected)
        {
            Answered("released");
            // Not ours. Answer anyway so the asker doesn't wait for us.
            net.Send(new JsonObject { ["type"] = "released", ["h"] = mac, ["id"] = reqId }, p);
            return;
        }
        bool byHand = force && !call && ((bool?)m["auto"] != true);
        // A call here comes first: only a tap on the other device takes the headphones away from it.
        if (InCall && !byHand)
        {
            Log.Write($"{p.Name} wants {h.Name} but there's a call here");
            Answered("busy");
            net.Send(new JsonObject { ["type"] = "busy", ["h"] = mac, ["id"] = reqId }, p);
            return;
        }
        if ((bool?)m["connected"] == true)
        {
            // Multipoint: they have them too. Pause here so the headphones follow their sound, and answer, so they
            // stop asking (a late repeat must not pause something started here since).
            lostAt = DateTime.UtcNow;
            suppressUntil = DateTime.UtcNow.AddSeconds(2);
            await Media.PauseAll();
            Answered("released");
            net.Send(new JsonObject { ["type"] = "released", ["h"] = mac, ["id"] = reqId }, p);
            Log.Write($"paused for {p.Name} (they play on {h.Name} now)");
            return;
        }
        // Only a phone call keeps them from an automatic switch (Windows can't tell; Android answers busy).
        if (PlayingHere && !force && !call)
        {
            Log.Write($"{p.Name} wants {h.Name} but it's playing here");
            Answered("busy");
            net.Send(new JsonObject { ["type"] = "busy", ["h"] = mac, ["id"] = reqId }, p);
            Notify?.Invoke($"{p.Name} wants {h.Name}", "Click to give them away.", null, () => _ = GiveTo(mac));
            return;
        }
        Log.Write($"releasing {h.Name} to {p.Name}{(call ? " (call)" : "")}");
        SetStatus($"Moving {h.Name} to {p.Name}…");
        bool let = await DisconnectLocal(mac);
        Answered("released");
        net.Send(new JsonObject { ["type"] = "released", ["h"] = mac, ["id"] = reqId }, p);
        lostAt = DateTime.UtcNow;
        if (!let)
        {
            Notify?.Invoke($"Couldn't switch {h.Name} to {p.Name}", "This PC couldn't let go of them.", false, null);
            return;
        }
        // Say how it went once the other device reports them (its beacon or hello says so within seconds).
        for (int i = 0; i < 30 && !p.Has(mac); i++) await Task.Delay(500);
        if (p.Has(mac))
            Notify?.Invoke($"{h.Name} switched to {p.Name}", "Playback here was paused. Click to take them back.", true, () => _ = Request(force: true));
        else
            Notify?.Invoke($"Couldn't switch {h.Name} to {p.Name}", $"{p.Name} didn't connect them. Click to take them back.", false, () => _ = Request(force: true));
    }

    async Task GiveTo(string mac)
    {
        await DisconnectLocal(mac);
        // The other device is waiting for its "busy" answer to be overridden; tell everyone it's free.
        net.Broadcast(new JsonObject { ["type"] = "freed", ["h"] = mac });
    }

    public void Dispose() { timer.Dispose(); net.Dispose(); }
}
