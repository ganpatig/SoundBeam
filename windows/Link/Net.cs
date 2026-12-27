using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace SoundBeam;

/// <summary>How a message came.</summary>
public enum Via { Wifi, Bluetooth }

/// <summary>Carries messages between your devices (<see cref="Net"/>; the tests join two hubs with a pretend one).</summary>
public interface ILink : IDisposable
{
    string SelfId { get; }
    /// <summary>A message for this device, checked and never twice.</summary>
    event Action<JsonObject, Via>? Received;
    /// <summary>Joined or left a network, or woke up.</summary>
    event Action? NetworkChanged;
    /// <summary>Headphones that just came out of their case were heard (see <see cref="WatchFor"/>).</summary>
    event Action<string>? HeadsetHeard;
    /// <summary>The headphones this PC knows, to read which ones a Bluetooth message means.</summary>
    Func<IEnumerable<string>> Macs { set; }
    /// <param name="nearby">Over Bluetooth too, for devices that aren't on this network.</param>
    void Tell(JsonObject m, bool nearby = false);
    void Send(JsonObject m, string id, bool nearby = false);
    void Listen(bool nearby);
    void WatchFor(IReadOnlyList<string> headsets);
    /// <summary>Another pair code. When this returns, no message from the old family is under way any more.</summary>
    void CodeChanged();
    /// <summary>A device whose clock is so far off that its messages look old, and by how much.</summary>
    TimeSpan? ClockOff { get; }
}

/// <summary>
/// Carries messages between your devices: straight from one to the other over Wi-Fi (UDP port 47810), and the few that
/// a headphone handoff needs over Bluetooth too (<see cref="Beacons"/>). No server is involved, and nothing is sent
/// while nothing changes and no list is open.
/// </summary>
public sealed class Net : ILink
{
    public const int Port = 47810;

    readonly Settings s;
    readonly Socket? udp;
    readonly HashSet<string> seen = new();
    readonly Queue<string> seenOrder = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> idByHash = new();
    /// <summary>Where each device was last heard. A sleeping phone's Wi-Fi drops broadcasts, not what's sent to it.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, IPEndPoint> at = new();
    /// <summary>Held while a message is opened and dealt with, and while the keys change: so never both at once.</summary>
    readonly object family = new();
    volatile Proto.Keys keys;
    long number = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    System.Threading.Timer? settle;
    volatile IPAddress[]? broadcast;

    readonly Beacons beacons;

    public string SelfId => s.Id;
    public event Action<JsonObject, Via>? Received;
    public event Action? NetworkChanged;
    public event Action<string>? HeadsetHeard;
    public Func<IEnumerable<string>> Macs { private get; set; } = () => [];
    public TimeSpan? ClockOff { get; private set; }
    readonly Clocks clocks = new();

    public Net(Settings settings, int port = Port, IPAddress? bind = null)
    {
        s = settings;
        keys = new Proto.Keys(s.Code);
        beacons = new Beacons(s.Id);
        beacons.Use(keys);
        beacons.Heard += OnBeacon;
        beacons.AddressHeard += a => HeadsetHeard?.Invoke(a.ToString("X12"));
        foreach (var (id, k) in s.KnownPeers)
            if (IPEndPoint.TryParse(k.Address ?? "", out var ep)) at[id] = ep;
        try
        {
            udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
            udp.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Bind(new IPEndPoint(bind ?? IPAddress.Any, port));
            new Thread(Listen) { IsBackground = true, Name = "Your devices" }.Start();
        }
        catch (SocketException e) { Log.Write("link: " + e.Message); }
        NetworkChange.NetworkAddressChanged += OnNetwork;
    }

    void OnNetwork(object? sender, EventArgs e)
    {
        broadcast = null;
        settle ??= new System.Threading.Timer(_ => { broadcast = null; NetworkChanged?.Invoke(); });
        try { settle.Change(1200, Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    public void CodeChanged()
    {
        string code = s.Code;
        var k = new Proto.Keys(code); // takes a moment
        lock (family)
        {
            if (code != s.Code) return; // changed again meanwhile
            keys = k;
            at.Clear();
            idByHash.Clear();
        }
        beacons.Use(k);
    }

    public void Listen(bool nearby) => beacons.Listen(nearby);

    public void WatchFor(IReadOnlyList<string> headsets) => beacons.Addresses = headsets
        .Select(h => ulong.TryParse(h, System.Globalization.NumberStyles.HexNumber, null, out var a) ? a : 0).Where(a => a != 0).ToArray();

    string? IdOf(string hash)
    {
        if (idByHash.TryGetValue(hash, out var id)) return id;
        foreach (string k in s.KnownPeers.Keys.ToArray()) idByHash.TryAdd(Convert.ToHexString(Proto.HashOf(k)), k);
        return idByHash.GetValueOrDefault(hash);
    }

    // ------------------------------------------------------------------------------------------ sending

    byte[] Pack(JsonObject m)
    {
        m["from"] = SelfId;
        m["seq"] = Interlocked.Increment(ref number);
        m["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return Proto.Seal(keys, m.ToJsonString());
    }

    void To(byte[] packet, IPEndPoint ep)
    {
        try { udp?.SendTo(packet, ep); }
        catch (SocketException) { } // no way there right now
        catch (ObjectDisposedException) { }
    }

    /// <summary>To everyone on this network, and straight to the devices met before.</summary>
    public void Tell(JsonObject m, bool nearby = false)
    {
        byte[] p = Pack(m);
        foreach (var a in broadcast ??= BroadcastAddresses()) To(p, new IPEndPoint(a, Port));
        foreach (var ep in at.Values) To(p, ep);
        if (nearby) beacons.Say(m);
    }

    public void Send(JsonObject m, string id, bool nearby = false)
    {
        m["to"] = id;
        byte[] p = Pack(m);
        if (at.TryGetValue(id, out var ep)) To(p, ep);
        else foreach (var a in broadcast ??= BroadcastAddresses()) To(p, new IPEndPoint(a, Port));
        if (nearby) beacons.Say(m);
    }

    static IPAddress[] BroadcastAddresses()
    {
        var list = new List<IPAddress> { IPAddress.Broadcast };
        foreach (var i in Speakers.Discovery.LocalNetwork.Interfaces()) list.Add(i.Broadcast);
        return list.Distinct().ToArray();
    }

    // ------------------------------------------------------------------------------------------ receiving

    void Listen()
    {
        var buf = new byte[65536];
        while (true)
        {
            EndPoint from = new IPEndPoint(IPAddress.Any, 0);
            int n;
            try { n = udp!.ReceiveFrom(buf, ref from); }
            catch (ObjectDisposedException) { return; }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.Interrupted or SocketError.OperationAborted) { return; }
            catch (SocketException) { continue; } // a device that's gone: "port unreachable"
            Hear(Via.Wifi, (IPEndPoint)from, () => Proto.Open(keys, buf.AsSpan(0, n)) is { } json ? JsonNode.Parse(json) as JsonObject : null);
        }
    }

    void OnBeacon(byte[] b) => Hear(Via.Bluetooth, null, () => Proto.ReadBeacon(keys, SelfId, b, IdOf, Macs(), DateTimeOffset.UtcNow));

    void Hear(Via via, IPEndPoint? from, Func<JsonObject?> open)
    {
        lock (family)
            try { if (open() is { } m) Deliver(m, via, from); }
            catch (Exception e) { Log.Write("link: " + e.Message); }
    }

    void Deliver(JsonObject m, Via via, IPEndPoint? from)
    {
        if ((string?)m["from"] is not { Length: > 0 and < 64 } id || id == SelfId) return;
        idByHash[Convert.ToHexString(Proto.HashOf(id))] = id;
        if ((string?)m["to"] is { } to && to != SelfId) return;
        if (via == Via.Wifi)
        {
            bool counts = clocks.Counts(id, DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds((long?)m["ts"] ?? 0), Environment.TickCount64 / 1000.0);
            if (ClockOff == null && clocks.Off is { } off) Log.Write($"link: a device's clock is off by {off.TotalMinutes:0} minutes: its messages can't be told from old ones");
            ClockOff = clocks.Off;
            if (!counts) return;
        }
        string key = $"{id}:{(long?)m["seq"]}:{(string?)m["type"]}";
        lock (seen)
        {
            if (!seen.Add(key)) return;
            seenOrder.Enqueue(key);
            while (seenOrder.Count > 2000) seen.Remove(seenOrder.Dequeue());
        }
        // Only now: a recorded message sent again from elsewhere mustn't change where the device is
        if (from != null)
        {
            at[id] = from;
            if (s.KnownPeers.TryGetValue(id, out var k)) k.Address = from.ToString();
        }
        Received?.Invoke(m, via);
    }

    public void Dispose()
    {
        NetworkChange.NetworkAddressChanged -= OnNetwork;
        settle?.Dispose();
        udp?.Dispose();
        beacons.Dispose();
    }
}
