using System.Text.Json.Nodes;

namespace SoundBeam.Tests;

/// <summary>
/// The air between your devices: a pretend Wi-Fi and Bluetooth that several hubs share. Every message goes through the
/// real encryption and the real, very short Bluetooth form, so what's lost there is lost here too.
/// </summary>
sealed class Air
{
    readonly List<Radio> radios = new();
    /// <summary>Decides which messages never arrive: (type, how many of that type were sent before).</summary>
    public Func<string, int, bool> Loses = (_, _) => false;
    readonly Dictionary<string, int> sent = new();
    public int Messages, Beacons;

    public Radio Join(Settings s)
    {
        var r = new Radio(this, s);
        lock (radios) radios.Add(r);
        return r;
    }

    bool Lost(JsonObject m)
    {
        lock (sent)
        {
            string type = m["type"]?.ToString() ?? "";
            int n = sent.GetValueOrDefault(type);
            sent[type] = n + 1;
            return Loses(type, n);
        }
    }

    public sealed class Radio(Air air, Settings s) : ILink
    {
        volatile Proto.Keys keys = new(s.Code);
        readonly object family = new(); // as in Net
        readonly HashSet<string> seen = new();
        long number = Random.Shared.Next(1_000_000);
        /// <summary>Which Wi-Fi it's on (null: none).</summary>
        public string? Wifi { get; set; } = "home";
        public bool Listening { get; private set; }
        public bool Asleep { get; set; }
        public string SelfId => s.Id;
        public event Action<JsonObject, Via>? Received;
        public event Action? NetworkChanged;
        public event Action<string>? HeadsetHeard;
        Func<IEnumerable<string>> macs = () => [];
        public Func<IEnumerable<string>> Macs { set => macs = value; }
        public IReadOnlyList<string> Watched { get; private set; } = [];

        public void Tell(JsonObject m, bool nearby = false) => Go(m, null, nearby);
        public void Send(JsonObject m, string id, bool nearby = false)
        {
            m["to"] = id;
            Go(m, id, nearby);
        }

        void Go(JsonObject m, string? to, bool nearby)
        {
            if (Asleep) return;
            m["from"] = SelfId;
            m["seq"] = Interlocked.Increment(ref number);
            m["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            byte[] packet = Proto.Seal(keys, m.ToJsonString());
            byte[]? beacon = nearby ? Proto.Beacon(keys, SelfId, (ushort)number, m, DateTimeOffset.UtcNow) : null;
            Interlocked.Increment(ref air.Messages);
            if (beacon != null) Interlocked.Increment(ref air.Beacons);
            if (air.Lost(m)) return;
            List<Radio> all;
            lock (air.radios) all = air.radios.Where(r => r != this && !r.Asleep).ToList();
            foreach (var r in all)
            {
                if (Wifi != null && r.Wifi == Wifi) _ = Task.Delay(4).ContinueWith(_ => { if (r.Wifi == Wifi) r.HearPacket(packet); });
                else if (beacon != null && r.Listening) _ = Task.Delay(150).ContinueWith(_ => r.HearBeacon(beacon, all.Append(this).Select(x => x.SelfId)));
            }
        }

        void HearPacket(byte[] p)
        {
            lock (family) if (Proto.Open(keys, p) is { } json) Hear(JsonNode.Parse(json)!.AsObject(), Via.Wifi);
        }

        void HearBeacon(byte[] b, IEnumerable<string> known)
        {
            string? Id(string hash) => known.FirstOrDefault(i => Convert.ToHexString(Proto.HashOf(i)) == hash);
            lock (family) if (Proto.ReadBeacon(keys, SelfId, b, Id, macs(), DateTimeOffset.UtcNow) is { } m) Hear(m, Via.Bluetooth);
        }

        void Hear(JsonObject m, Via via)
        {
            if ((string?)m["to"] is { } to && to != SelfId) return;
            lock (seen) if (!seen.Add($"{m["from"]}:{m["seq"]}:{m["type"]}")) return;
            try { Received?.Invoke(m, via); } catch (InvalidOperationException) { } // as Net does: an odd message is only logged
        }

        public void Move(string? wifi) { Wifi = wifi; NetworkChanged?.Invoke(); }
        public void HeadsetWakes(string mac) { if (Watched.Contains(mac)) HeadsetHeard?.Invoke(mac); }
        public void Listen(bool nearby) => Listening = nearby;
        public void WatchFor(IReadOnlyList<string> headsets) => Watched = headsets;
        public void CodeChanged()
        {
            var k = new Proto.Keys(s.Code);
            lock (family) keys = k;
        }
        public TimeSpan? ClockOff => null;
        public void Dispose() => Asleep = true;
    }
}

/// <summary>A pair of Bluetooth headphones that only connects to one device at a time, as most do.</summary>
sealed class PretendBuds(string mac, string name, bool worn = true)
{
    public readonly string Mac = mac, Name = name;
    public readonly bool Worn = worn;
    public volatile PretendDevice? On;
    public volatile bool InCase;
    public int Connects;
}

/// <summary>A phone or PC with SoundBeam: a hub, headphones and something that plays.</summary>
sealed class PretendDevice : IHeadphones, IDisposable
{
    public readonly Settings Settings;
    public readonly Air.Radio Radio;
    public readonly Hub Hub;
    readonly PretendBuds[] buds;
    public readonly List<News> News = new();
    public volatile bool Playing;
    public int Pauses;
    /// <summary>When it last made a sound, out loud, while its headphones were gone.</summary>
    public volatile bool PlayedOutLoud;

    public PretendDevice(Air air, string name, params PretendBuds[] buds)
    {
        Settings = new Settings { Name = name, Id = "id-" + name.Replace(' ', '-'), Code = "K7Q2-M9XP-4HDT" };
        this.buds = buds;
        Radio = air.Join(Settings);
        Hub = new Hub(Settings, Radio, this) { SoundOnSpeakers = () => OnSpeakers };
        Hub.Notify += n => { lock (News) News.Add(n); };
    }

    public bool OnSpeakers { get; set; }

    public List<Headset> List() => buds.Select(b => new Headset(b.Mac, b.Name, b.On == this, []) { Worn = b.Worn, OutputId = b.On == this ? "out-" + b.Mac : null }).ToList();

    public async Task<bool> Connect(string mac, bool deep)
    {
        var b = buds.First(x => x.Mac == mac);
        await Task.Delay(150);
        if (b.InCase || b.On != null && b.On != this) return false;
        b.On = this;
        Interlocked.Increment(ref b.Connects);
        Hub.HeadphonesChanged();
        return true;
    }

    public async Task<bool> Disconnect(string mac)
    {
        var b = buds.First(x => x.Mac == mac);
        await Task.Delay(120);
        if (b.On == this)
        {
            if (Playing) PlayedOutLoud = true; // it carries on from the device's own speakers
            b.On = null;
        }
        Hub.HeadphonesChanged();
        return true;
    }

    public Task PauseMusic()
    {
        Interlocked.Increment(ref Pauses);
        Playing = false;
        Hub.SetPlaying(false);
        return Task.CompletedTask;
    }

    public void Play(bool pressed = true)
    {
        Playing = true;
        Hub.PlaybackStarted(pressed);
        Hub.SetPlaying(true);
    }

    public void Pause() { Playing = false; Hub.SetPlaying(false); }

    /// <summary>Someone chooses them in the list.</summary>
    public void Take(string mac, bool works)
    {
        bool? ok = null;
        _ = Task.Run(async () => ok = await Hub.Bring(mac));
        PretendPc.Until(() => ok != null, 12);
        Assert.Equal(works, ok);
    }

    public bool Knows(string name) => Hub.Peers.Any(p => p.Name == name && p.Here);
    public string LastNews { get { lock (News) return News.Count == 0 ? "" : $"{News[^1].Title}: {News[^1].Text}"; } }

    public void Dispose() => Hub.Dispose();
}
