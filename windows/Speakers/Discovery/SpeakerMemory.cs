using System.Net.Sockets;

namespace SoundBeam.Speakers.Discovery;

/// <summary>One way to reach a speaker, as it was last seen: kept in the settings, so the list is there at once.</summary>
public sealed class KnownWay
{
    public required NetDevice Device { get; set; }
    /// <summary>The speaker's id in SoundBeam. It stays the same when the router gives the speaker another address.</summary>
    public string Speaker { get; set; } = "";
    public DateTime Seen { get; set; }
}

/// <summary>
/// The speakers this PC knows. A search never empties the list: what it finds is added as it comes, a speaker that was
/// there and isn't found is asked directly, and only one that stays silent twice goes. Speakers from earlier days come
/// back the moment they answer at the address they had, long before a search finds them.
/// </summary>
/// <remarks>Not thread-safe: the engine calls it under its own lock.</remarks>
public sealed class SpeakerMemory
{
    /// <summary>A speaker not seen for this long is forgotten.</summary>
    private static readonly TimeSpan Forget = TimeSpan.FromDays(90);

    private sealed class Entry(KnownWay way)
    {
        public readonly KnownWay Way = way;
        public bool Here;
        public int Missed;
        /// <summary>The search that heard it last.</summary>
        public int Heard;
    }

    private readonly Dictionary<string, Entry> _all = new();
    private int _search = 1;
    private List<NetSpeaker>? _here;

    public SpeakerMemory(IEnumerable<KnownWay>? saved = null)
    {
        foreach (KnownWay w in saved ?? [])
            if (w.Device is { Id.Length: > 0, Host.Length: > 0 } && w.Speaker.Length > 0 && DateTime.UtcNow - w.Seen < Forget)
                _all.TryAdd(w.Device.Id, new Entry(w));
    }

    /// <summary>The speakers in this network right now, by name.</summary>
    public List<NetSpeaker> Here => _here ??= NetSpeakers.Group(_all.Values.Where(e => e.Here).Select(e => e.Way.Device), HostSpeaker);

    public List<KnownWay> ToSave() => _all.Values.Select(e => e.Way).OrderByDescending(w => w.Seen).Take(200).ToList();

    /// <summary>These answered. True if the list looks different now.</summary>
    /// <param name="asked">Not heard in the search: something answered at the address it had. By now that can be another speaker.</param>
    public bool Found(IEnumerable<NetDevice> devices, DateTime? at = null, bool asked = false)
    {
        bool changed = false;
        foreach (NetDevice d in devices)
        {
            // Another speaker has this address now (another home, or the router moved them around)
            foreach (var (id, e) in _all)
                if (id != d.Id && e.Here && Same(e.Way.Device, d))
                {
                    e.Here = false;
                    changed = true;
                }
            if (!_all.TryGetValue(d.Id, out Entry? known))
                _all[d.Id] = known = new Entry(new KnownWay { Device = d, Speaker = NewSpeaker(d) });
            // One speaker is never at two addresses
            string host = NetSpeakers.GroupKey(d);
            var elsewhere = _all.Values.Where(e => e != known && e.Here && e.Way.Speaker == known.Way.Speaker && NetSpeakers.GroupKey(e.Way.Device) != host).ToList();
            if (elsewhere.Count > 0)
            {
                bool both = elsewhere.Any(e => e.Heard == _search);
                if (both && asked) continue;
                changed = true;
                if (!both) foreach (Entry e in elsewhere) e.Here = false; // it moved: its other ways will be heard there in a moment
                else
                {
                    // Two speakers that had the same address once, one after the other
                    known.Here = false;
                    known.Way.Speaker = NewSpeaker(d);
                }
            }
            if (!asked) known.Heard = _search;
            NetDevice now = Complete(d, known.Way.Device);
            changed |= !known.Here || !Alike(now, known.Way.Device);
            known.Way.Device = now;
            known.Way.Seen = at ?? DateTime.UtcNow;
            known.Here = true;
            known.Missed = 0;
        }
        if (changed) _here = null;
        return changed;
    }

    /// <summary>Ways that aren't confirmed: from earlier days (<paramref name="here"/> false), or here but not in this search.</summary>
    public List<NetDevice> Unconfirmed(bool here, IReadOnlySet<string> found) =>
        _all.Values.Where(e => e.Here == here && !found.Contains(e.Way.Device.Id)).Select(e => e.Way.Device).ToList();

    /// <summary>A search ended. What neither it nor a direct question reached twice in a row isn't here any more.</summary>
    /// <param name="keep">Speakers that stay whatever the search says: this PC plays on them.</param>
    public bool Searched(IReadOnlySet<string> found, Func<string, bool> keep)
    {
        bool changed = false;
        foreach (Entry e in _all.Values)
            if (e.Here && !found.Contains(e.Way.Device.Id) && !keep(e.Way.Speaker) && ++e.Missed >= 2)
            {
                e.Here = false;
                changed = true;
            }
        if (changed) _here = null;
        _search++;
        return changed;
    }

    /// <summary>Another network: nothing is here until it answers.</summary>
    public void Left(Func<string, bool> keep)
    {
        foreach (Entry e in _all.Values) if (!keep(e.Way.Speaker)) e.Here = false;
        _here = null;
    }

    /// <summary>
    /// A quick knock on the speaker's own port: something that isn't there doesn't answer. False too for the ways that
    /// have no port to knock on (SoundBeam Live).
    /// </summary>
    public static bool Answers(NetDevice d, TimeSpan patience)
    {
        int port = d.Protocol switch
        {
            NetProtocol.Live => 0,
            NetProtocol.Receiver when d.TxtValue("live") == "1" => 0,
            _ when d.Renderer != null => Uri.TryCreate(d.Renderer.AvTransportUrl, UriKind.Absolute, out Uri? u) ? u.Port : 0,
            _ => d.Port,
        };
        if (port <= 0) return false;
        try
        {
            using var c = new TcpClient();
            return c.ConnectAsync(d.Host, port).Wait(patience) && c.Connected;
        }
        catch (AggregateException) { return false; } // refused, or no way there
    }

    private static bool Same(NetDevice a, NetDevice b) =>
        a.Host == b.Host && a.Port == b.Port && Kind(a.Protocol) == Kind(b.Protocol) && a.Renderer == null && b.Renderer == null;

    private static NetProtocol Kind(NetProtocol p) => p == NetProtocol.AirPlay2 ? NetProtocol.AirPlay : p;

    private static bool Alike(NetDevice a, NetDevice b) =>
        a.Name == b.Name && a.Protocol == b.Protocol && a.Host == b.Host && a.Port == b.Port && a.Model == b.Model && a.Renderer == b.Renderer
        && a.Txt.Count == b.Txt.Count && a.Txt.All(x => b.Txt.GetValueOrDefault(x.Key) == x.Value);

    /// <summary>
    /// A search can hear one half of what an AirPlay speaker says. The other half is kept from before: that it speaks
    /// AirPlay 2, and its port for AirPlay 1 (without which a Sonos would be tried the slow way first).
    /// </summary>
    private static NetDevice Complete(NetDevice now, NetDevice before)
    {
        if (now.Host != before.Host || !NetSpeakers.IsAirPlay(now.Protocol)) return now;
        if (now.Protocol == NetProtocol.AirPlay && before.Protocol == NetProtocol.AirPlay2)
        {
            var txt = new Dictionary<string, string>(before.Txt) { ["raopport"] = now.Port.ToString() };
            return before with { Txt = txt };
        }
        if (now.TxtValue("raopport") == null && before.TxtValue("raopport") is { } port)
            return now with { Txt = new Dictionary<string, string>(now.Txt) { ["raopport"] = port } };
        return now;
    }

    private string NewSpeaker(NetDevice d)
    {
        string host = NetSpeakers.GroupKey(d);
        // The same box as another way that's here
        if (HostSpeaker(host) is { } known) return known;
        string id = "net:" + host;
        for (int n = 2; _all.Values.Any(e => e.Way.Speaker == id && NetSpeakers.GroupKey(e.Way.Device) != host); n++) id = $"net:{host}#{n}";
        return id;
    }

    /// <summary>The id of the speaker at an address: the one most of its ways already have.</summary>
    private string? HostSpeaker(string host) =>
        _all.Values.Where(e => e.Here && NetSpeakers.GroupKey(e.Way.Device) == host)
            .GroupBy(e => e.Way.Speaker).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal).FirstOrDefault()?.Key;
}
