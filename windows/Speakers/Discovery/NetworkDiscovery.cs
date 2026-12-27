using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using SoundBeam.Speakers.Live;

namespace SoundBeam.Speakers.Discovery;

/// <summary>Runs every discovery mechanism in parallel and merges the results into one device list.</summary>
public static class NetworkDiscovery
{
    public const string AirPlayType = "_airplay._tcp.local";
    public const string RaopType = "_raop._tcp.local";
    public const string CastType = "_googlecast._tcp.local";
    public const string AriaCastType = "_audiocast._tcp.local";
    public const int AriaCastPort = 12889;

    /// <param name="found">Told about speakers as they answer (some within a tenth of a second), on any thread.</param>
    public static List<NetDevice> Scan(CancellationToken cancel = default, Action<string>? log = null, Action<IReadOnlyList<NetDevice>>? found = null)
    {
        var mdns = Task.Run(() => Safe(() => Mdns.Browse([AirPlayType, RaopType, CastType, AriaCastType], TimeSpan.FromSeconds(3), cancel,
            soFar: found == null ? null : s => found(FromMdns(s))), [], "mDNS", log));
        var ssdp = Task.Run(() => Safe(() => Ssdp.Scan(TimeSpan.FromSeconds(3.5), cancel,
            found == null ? null : r => found([FromUpnp(r)])), new SsdpResult([], []), "SSDP", log));
        var aria = Task.Run(() => Safe(() => AriaCastBroadcast(cancel), [], "AriaCast", log));
        var live = Task.Run(() => Safe(() => LiveProtocol.Discover(TimeSpan.FromSeconds(1.5), cancel), [], "Live", log));

        var devices = new List<NetDevice>();
        List<MdnsService> services = mdns.GetAwaiter().GetResult();
        devices.AddRange(FromMdns(services));
        devices.AddRange(aria.GetAwaiter().GetResult());
        foreach (LiveProtocol.Found f in live.GetAwaiter().GetResult())
        {
            devices.Add(f.Kind == "receiver"
                ? new NetDevice("rx:" + f.Host, f.Name, NetProtocol.Receiver, f.Host, f.Port, new Dictionary<string, string> { ["live"] = "1" }, Model: "SoundBeam Receiver")
                : new NetDevice("live:" + f.Host, f.Name, NetProtocol.Live, f.Host, f.Port, new Dictionary<string, string>(), Model: "Listening"));
        }

        SsdpResult res = ssdp.GetAwaiter().GetResult();
        devices.AddRange(res.Renderers.Select(FromUpnp));
        if (res.HeosHosts.Count > 0)
        {
            devices.AddRange(Safe(() =>
            {
                using var c = new HeosClient(res.HeosHosts[0]).Connect();
                return c.Players().Select(p => new NetDevice("heos:" + p.Pid, p.Name, NetProtocol.Heos,
                    p.Ip.Length > 0 ? p.Ip : res.HeosHosts[0], HeosClient.Port,
                    new Dictionary<string, string> { ["pid"] = p.Pid.ToString() }, Model: p.Model)).ToList();
            }, [], "HEOS", log));
        }

        // Prefer the low-delay Live connection over AriaCast for SoundBeam Receivers.
        var liveHosts = devices.Where(d => d.Protocol == NetProtocol.Receiver && d.TxtValue("live") == "1").Select(d => d.Host).ToHashSet();
        devices.RemoveAll(d => d.Protocol == NetProtocol.Receiver && d.TxtValue("live") != "1" && liveHosts.Contains(d.Host));

        var all = devices.GroupBy(d => d.Id).Select(g => g.First())
            .OrderBy(d => d.Protocol).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        found?.Invoke(all);
        return all;
    }

    private static List<NetDevice> FromMdns(List<MdnsService> services) =>
        [.. AirPlay(services), .. Cast(services), .. services.Where(s => s.Type == AriaCastType).Select(s => AriaDevice(s.Instance, s.Host, s.Port, s.Txt))];

    private static NetDevice FromUpnp(UpnpRenderer r) =>
        new("upnp:" + r.Id, r.Name, r.IsSonos ? NetProtocol.Sonos : NetProtocol.Dlna, r.Host, 0,
            new Dictionary<string, string>(), r, string.Join(" ", new[] { r.Manufacturer, r.Model }.Where(x => x.Length > 0)));

    private static T Safe<T>(Func<T> f, T fallback, string what, Action<string>? log)
    {
        try
        {
            return f();
        }
        catch (Exception ex)
        {
            log?.Invoke($"{what} discovery failed: {ex.Message}");
            return fallback;
        }
    }

    // ------------------------------------------------------------------------------ AirPlay

    public static long Features(IReadOnlyDictionary<string, string> txt)
    {
        string? f = txt.GetValueOrDefault("features") ?? txt.GetValueOrDefault("ft");
        if (f == null) return 0;
        string[] parts = f.Split(',').Select(p => p.Trim().Replace("0x", "", StringComparison.OrdinalIgnoreCase)).ToArray();
        long lo = parts.Length > 0 && long.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out long a) ? a : 0;
        long hi = parts.Length > 1 && long.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out long b) ? b : 0;
        return (lo & 0xFFFFFFFFL) | (hi << 32);
    }

    internal static List<NetDevice> AirPlay(List<MdnsService> services)
    {
        var out_ = new List<NetDevice>();
        var v2Macs = new HashSet<string>();
        var raopPorts = new Dictionary<string, int>();
        foreach (MdnsService s in services.Where(s => s.Type == RaopType))
            raopPorts[s.Instance.Split('@')[0].ToUpperInvariant()] = s.Port;

        foreach (MdnsService s in services.Where(s => s.Type == AirPlayType))
        {
            long f = Features(s.Txt);
            bool audio = (f & (1L << 9)) != 0;
            bool pairing = (f & (1L << 48)) != 0;
            string? mac = s.Txt.GetValueOrDefault("deviceid")?.Replace(":", "").ToUpperInvariant();
            if (mac == null || !audio || !pairing) continue;   // fall back to the _raop entry for AirPlay 1
            v2Macs.Add(mac);
            var txt = new Dictionary<string, string>(s.Txt);
            if (raopPorts.TryGetValue(mac, out int rp)) txt["raopport"] = rp.ToString();
            string model = string.Join(" ", new[] { s.Txt.GetValueOrDefault("manufacturer"), s.Txt.GetValueOrDefault("model") }.Where(x => !string.IsNullOrEmpty(x)));
            out_.Add(new NetDevice("airplay:" + mac, s.Instance, NetProtocol.AirPlay2, s.Host, s.Port, txt, Model: model.Length > 0 ? model : null));
        }
        foreach (MdnsService s in services.Where(s => s.Type == RaopType))
        {
            string mac = s.Instance.Split('@')[0].ToUpperInvariant();
            if (v2Macs.Contains(mac)) continue;
            int at = s.Instance.IndexOf('@');
            out_.Add(new NetDevice("airplay:" + mac, at >= 0 ? s.Instance[(at + 1)..] : s.Instance, NetProtocol.AirPlay, s.Host, s.Port, s.Txt, Model: s.Txt.GetValueOrDefault("am")));
        }
        return out_;
    }

    private static IEnumerable<NetDevice> Cast(List<MdnsService> services) =>
        services.Where(s => s.Type == CastType).Select(s => new NetDevice(
            "cast:" + (s.Txt.GetValueOrDefault("id") ?? s.Instance),
            s.Txt.GetValueOrDefault("fn") ?? s.Instance,
            NetProtocol.Cast, s.Host, s.Port, s.Txt, Model: s.Txt.GetValueOrDefault("md")));

    // ------------------------------------------------------------------------------ AriaCast

    private static NetDevice AriaDevice(string name, string host, int port, IReadOnlyDictionary<string, string> txt)
    {
        bool ours = txt.GetValueOrDefault("platform")?.Contains("SoundBeam", StringComparison.OrdinalIgnoreCase) == true;
        return new NetDevice($"aria:{host}:{port}", name, ours ? NetProtocol.Receiver : NetProtocol.AriaCast, host, port, txt, Model: txt.GetValueOrDefault("platform"));
    }

    private static List<NetDevice> AriaCastBroadcast(CancellationToken cancel)
    {
        var found = new Dictionary<string, NetDevice>();
        var senders = LocalNetwork.OpenSockets(broadcast: true);
        try
        {
            byte[] msg = "DISCOVER_AUDIOCAST"u8.ToArray();
            for (int round = 0; round < 2; round++)
            {
                foreach (var (iface, s) in senders)
                {
                    foreach (IPAddress t in new[] { iface.Broadcast, IPAddress.Broadcast })
                    {
                        try { s.SendTo(msg, new IPEndPoint(t, 12888)); } catch { }
                    }
                }
            }
            LocalNetwork.Receive(senders.Select(s => s.Socket).ToList(), TimeSpan.FromSeconds(2), (d, from) =>
            {
                try
                {
                    if (JsonNode.Parse(Encoding.UTF8.GetString(d)) is not JsonObject j) return;
                    string host = from.Address.ToString(); // not what it says: an answer mustn't lead to some other machine
                    int port = j["port"] is JsonValue p && p.TryGetValue(out int v) ? v : AriaCastPort;
                    var txt = new Dictionary<string, string>();
                    if (j["platform"]?.GetValue<string>() is { Length: > 0 } plat) txt["platform"] = plat;
                    string name = j["server_name"]?.GetValue<string>() ?? "AriaCast receiver";
                    lock (found) found[$"{host}:{port}"] = AriaDevice(name, host, port, txt);
                }
                catch
                {
                }
            }, cancel);
        }
        finally
        {
            foreach (var (_, s) in senders) s.Dispose();
        }
        return found.Values.ToList();
    }
}
