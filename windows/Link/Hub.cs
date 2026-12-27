using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace SoundBeam;

/// <summary>One of your devices, as it last described itself. A finished picture: a new message makes a new one.</summary>
public sealed record Peer(string Id)
{
    public string Name { get; init; } = "";
    public string Plat { get; init; } = "";
    /// <summary>The headphones paired there (address), and whether they're connected there.</summary>
    public IReadOnlyDictionary<string, bool> Headsets { get; init; } = new Dictionary<string, bool>();
    /// <summary>The network speakers it plays on.</summary>
    public IReadOnlyList<PeerSpeakerState> Speakers { get; init; } = [];
    public bool Playing { get; init; }
    public bool Call { get; init; }
    /// <summary>It answered over Wi-Fi when it was last asked.</summary>
    public bool Here { get; init; }
    public double Heard { get; init; } = double.NegativeInfinity;
    public bool Has(string mac) => Headsets.GetValueOrDefault(mac);
    public bool IsPhone => Plat == "android";
}

/// <summary>A sentence for the user about what just happened.</summary>
/// <param name="Ok">True: it worked. False: it didn't. Null: just so you know.</param>
public sealed record News(string Title, string Text, bool? Ok, Action? Click);

/// <summary>What the hub needs from Windows (the tests hand in pretend headphones).</summary>
public interface IHeadphones
{
    List<Headset> List();
    Task<bool> Connect(string mac, bool deep);
    Task<bool> Disconnect(string mac);
    Task PauseMusic();
}

sealed class WindowsHeadphones : IHeadphones
{
    public List<Headset> List() => BtAudio.List();
    public Task<bool> Connect(string mac, bool deep) => BtAudio.ConnectAsync(mac, deep);
    public Task<bool> Disconnect(string mac) => BtAudio.DisconnectAsync(mac);
    public Task PauseMusic() => Media.PauseAll();
}

/// <summary>
/// Your devices together: which headphones are where, which speakers each of them plays on, and moving both between them.
/// <para>
/// Headphones follow you: when something starts to play here, the device that has them pauses and lets go, and they
/// connect here. A call comes first, and the newest press of play wins, like AirPods.
/// </para>
/// <para>
/// Nothing runs while nothing happens: devices tell each other when something changes, and ask when a list is opened.
/// </para>
/// </summary>
public sealed partial class Hub : IDisposable
{
    /// <summary>A device on the same Wi-Fi answers within this many seconds, or it isn't there.</summary>
    const double AnswerWithin = 1.2;
    /// <summary>Over Bluetooth it takes longer: phones listen one second in four.</summary>
    const double AnswerNearby = 5;
    /// <summary>Letting go of headphones can take Windows this long.</summary>
    const double LetGoWithin = 12;

    readonly Settings s;
    readonly ILink link;
    readonly IHeadphones phones;
    readonly object gate = new();
    readonly ConcurrentDictionary<string, Peer> peers = new();
    volatile IReadOnlyList<Headset> local = [];

    public event Action? Changed;
    public event Action<News>? Notify;

    /// <summary>The headphones being moved, and what's happening with them.</summary>
    public sealed record Move(string Mac, string Text, bool Quiet)
    {
        /// <summary>They've left; it only isn't known yet that they arrived. No reason to wait before taking them back.</summary>
        public bool Left { get; init; }
    }
    volatile Move? moving;

    sealed class Answers
    {
        public readonly TaskCompletionSource Ok = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    readonly Dictionary<string, Answers> pending = new();
    /// <summary>Requests answered lately and what was said: the asker repeats until it hears back.</summary>
    readonly Dictionary<string, string> handled = new();

    bool playing, call, lettingGo, open;
    double stoppedAt = double.NegativeInfinity, suppressUntil, startedAt = double.NegativeInfinity, askedAt = double.NegativeInfinity, watchedUntil;
    string lastSaid = "", lastVolumes = "";
    readonly System.Threading.Timer say, list, check;

    public Hub(Settings settings, ILink link, IHeadphones phones)
    {
        s = settings;
        this.link = link;
        this.phones = phones;
        foreach (var (id, k) in s.KnownPeers) peers[id] = new Peer(id) { Name = k.Name, Plat = k.Plat };
        say = new(_ => SayNow());
        list = new(_ => ReadHeadphones());
        check = new(_ => Ask());
        link.Macs = () => local.Select(h => h.Mac);
        link.Received += OnMessage;
        link.HeadsetHeard += OnHeadsetHeard;
        link.NetworkChanged += () => { Ask(); Changed?.Invoke(); };
        Task.Run(() => { ReadHeadphones(); Ask(); });
    }

    static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

    // ------------------------------------------------------------------------------------------ how things are

    public string SelfId => link.SelfId;
    public IReadOnlyList<Headset> Headsets => local;
    public Move? Moving => moving;
    public bool InCall => call;
    /// <summary>One of your devices has the wrong time by this much, so its messages can't be told from recorded ones.</summary>
    public TimeSpan? ClockOff => link.ClockOff;

    /// <summary>Your other devices: those here first.</summary>
    public IReadOnlyList<Peer> Peers => peers.Values.Where(p => p.Name != "").OrderByDescending(p => p.Here).ThenBy(p => p.Name).ToList();

    /// <summary>The device that has the headphones, as far as is known.</summary>
    public Peer? OwnerOf(string mac) => peers.Values.Where(p => p.Has(mac)).OrderByDescending(p => p.Heard).FirstOrDefault();

    /// <summary>The headphones that follow you: the pair picked in the settings, else the one in use.</summary>
    public Headset? Following
    {
        get
        {
            var worn = local.Where(h => h.Worn).ToList();
            return worn.FirstOrDefault(h => h.Mac == s.HeadsetMac) ?? worn.FirstOrDefault(h => h.Connected)
                ?? worn.FirstOrDefault(h => OwnerOf(h.Mac) != null) ?? worn.FirstOrDefault();
        }
    }

    /// <summary>Windows' outputs changed: maybe headphones connected or left.</summary>
    public void HeadphonesChanged() { try { list.Change(250, Timeout.Infinite); } catch (ObjectDisposedException) { } }

    void ReadHeadphones()
    {
        List<Headset> now;
        try { now = phones.List(); }
        catch (Exception e) { Log.Write("headphones: " + e.Message); return; }
        bool changed = !now.Select(h => (h.Mac, h.Connected, h.Name)).SequenceEqual(local.Select(h => (h.Mac, h.Connected, h.Name)));
        local = now;
        if (!changed) return;
        Say();
        UpdateListening();
        Changed?.Invoke();
    }

    /// <summary>
    /// Bluetooth is listened to only while headphones are connected here that a device which isn't on this Wi-Fi may
    /// want, or while a list is open. Then it's also checked every few minutes whether the others are still here.
    /// </summary>
    void UpdateListening()
    {
        bool worn = local.Any(h => h.Worn && h.Connected), away = peers.Values.Any(p => !p.Here && p.Name != "");
        link.Listen(away && (worn && s.Auto || open || moving != null));
        bool others = !peers.IsEmpty;
        try { check.Change(open && others ? 8000 : worn && others ? 180_000 : Timeout.Infinite, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    /// <summary>A list is on screen (or gone again): ask the others how things are, and hear of every change.</summary>
    public void Watch(bool on)
    {
        open = on;
        if (on) { HeadphonesChanged(); Ask(); }
        UpdateListening();
    }

    // ------------------------------------------------------------------------------------------ telling each other

    JsonObject Hello(bool ask = false)
    {
        var hs = new JsonArray();
        foreach (var h in local) hs.Add(new JsonObject { ["h"] = h.Mac, ["n"] = h.Name, ["c"] = h.Connected });
        var m = new JsonObject
        {
            ["type"] = "hello", ["name"] = s.Name, ["plat"] = "windows", ["playing"] = playing, ["call"] = call, ["hs"] = hs, ["sp"] = SpeakersJson(),
        };
        if (ask) m["ask"] = true;
        return m;
    }

    /// <summary>Something changed here: the others hear it in a moment, once for several changes.</summary>
    void Say() { try { say.Change(60, Timeout.Infinite); } catch (ObjectDisposedException) { } }

    void SayNow()
    {
        var m = Hello();
        string volumes = m["sp"]!.ToJsonString();
        // A volume alone is only news to someone who has the list open
        foreach (var x in m["sp"]!.AsArray()) x!.AsObject().Remove("v");
        string state = m.ToJsonString();
        if (state == lastSaid && (volumes == lastVolumes || Now > watchedUntil)) return;
        bool news = state != lastSaid;
        lastSaid = state;
        lastVolumes = volumes;
        if (peers.IsEmpty) return;
        link.Tell(Hello());
        // Wi-Fi may lose one; what's lost would only be missed until the next list is opened, but that looks wrong
        if (news) _ = Task.Delay(400).ContinueWith(_ => link.Tell(Hello()), TaskScheduler.Default);
    }

    /// <summary>Asks every device how things are. Those that don't answer aren't here.</summary>
    public void Ask()
    {
        double at = Now;
        askedAt = at;
        link.Tell(Hello(ask: true));
        if (open && peers.Values.Any(p => !p.Here)) link.Tell(new JsonObject { ["type"] = "who" }, nearby: true);
        _ = Task.Run(async () =>
        {
            await Task.Delay(700);
            if (peers.Values.Any(p => p.Heard < at)) link.Tell(Hello(ask: true));
            await Task.Delay(1300);
            bool gone = false;
            foreach (var p in peers.Values)
                if (p.Here && p.Heard < at) gone |= Change(p.Id, x => x.Heard < at ? x with { Here = false, Speakers = [], Playing = false } : x);
            UpdateListening();
            if (gone) Changed?.Invoke();
        });
    }

    bool Change(string id, Func<Peer, Peer> how)
    {
        while (peers.TryGetValue(id, out var old))
        {
            var now = how(old);
            if (ReferenceEquals(now, old)) return false;
            if (peers.TryUpdate(id, now, old)) return true;
        }
        return false;
    }

    void OnMessage(JsonObject m, Via via)
    {
        string type = (string?)m["type"] ?? "", id = (string)m["from"]!;
        bool isNew = !peers.ContainsKey(id);
        var p = peers.GetOrAdd(id, i => new Peer(i));
        bool wasHere = p.Here;
        Change(id, x => x with { Heard = Now, Here = via == Via.Wifi || x.Here });
        if (!wasHere && via == Via.Wifi) UpdateListening();
        switch (type)
        {
            case "hello" when via == Via.Bluetooth:
                Change(id, x => x with
                {
                    Playing = (bool?)m["playing"] == true, Call = (bool?)m["call"] == true,
                    Headsets = x.Headsets.Keys.Append((string?)m["hc"]).OfType<string>().Distinct().ToDictionary(h => h, h => h == (string?)m["hc"]),
                });
                Changed?.Invoke();
                break;
            case "hello":
                ReadHello(m, id);
                if ((bool?)m["ask"] == true)
                {
                    watchedUntil = Now + 20;
                    link.Send(Hello(), id);
                }
                else if (isNew) link.Send(Hello(ask: true), id);
                Changed?.Invoke();
                break;
            case "who":
                if (local.Any(h => h.Worn && h.Connected)) link.Send(Hello(), id, nearby: via == Via.Bluetooth);
                break;
            case "bye":
                Change(id, x => x with { Here = false, Speakers = [], Playing = false });
                Changed?.Invoke();
                break;
            case "want":
                _ = OnWant(m, p, via);
                break;
            case "ok" or "released" or "busy":
                Answers? a;
                lock (gate) pending.TryGetValue((string?)m["id"] ?? "", out a);
                a?.Ok.TrySetResult();
                if (type != "ok") a?.Done.TrySetResult(type);
                break;
            default:
                OnSpeakerMessage(type, m, p, via);
                break;
        }
    }

    void ReadHello(JsonObject m, string id)
    {
        var hs = new Dictionary<string, bool>();
        foreach (var h in (m["hs"] as JsonArray)?.OfType<JsonObject>().Take(32) ?? [])
            if ((string?)h["h"] is { Length: 12 } mac) hs[mac.ToUpperInvariant()] = (bool?)h["c"] == true;
        static string Short(string? t, string or) => string.IsNullOrWhiteSpace(t) ? or : t.Length > 60 ? t[..60] : t;
        string name = Short((string?)m["name"], "Device"), plat = Short((string?)m["plat"], "");
        Change(id, x => x with
        {
            Name = name, Plat = plat, Playing = (bool?)m["playing"] == true, Call = (bool?)m["call"] == true, Headsets = hs, Speakers = ReadSpeakers(m),
        });
        lock (gate)
        {
            if (s.KnownPeers.TryGetValue(id, out var k) && k.Name == name && k.Plat == plat) return;
            // One with the same name that isn't here is the same device set up again: don't keep it twice
            foreach (var old in s.KnownPeers.Where(kv => kv.Key != id && kv.Value.Name == name && kv.Value.Plat == plat && peers.GetValueOrDefault(kv.Key)?.Here != true).Select(kv => kv.Key).ToList())
            {
                s.KnownPeers.TryRemove(old, out _);
                peers.TryRemove(old, out _);
            }
            s.KnownPeers[id] = new KnownPeer { Name = name, Plat = plat, Address = k?.Address };
        }
        Log.Write($"devices: {name} ({plat})");
        s.Save(gate);
    }

    /// <summary>This PC's name changed.</summary>
    public void NameChanged() => Say();

    /// <summary>Another pair code: another family of devices.</summary>
    public void CodeChanged()
    {
        link.CodeChanged(); // first: after it, no message from the old ones can bring them back
        lock (gate) s.KnownPeers.Clear();
        peers.Clear();
        s.Save(gate);
        Ask();
        Changed?.Invoke();
    }

    /// <summary>Forgets a device of yours that's gone for good.</summary>
    public void Forget(string id)
    {
        lock (gate) s.KnownPeers.TryRemove(id, out _);
        peers.TryRemove(id, out _);
        s.Save(gate);
        Changed?.Invoke();
    }

    public void Dispose()
    {
        if (!peers.IsEmpty) link.Tell(new JsonObject { ["type"] = "bye" });
        say.Dispose();
        list.Dispose();
        check.Dispose();
        link.Dispose();
    }
}
