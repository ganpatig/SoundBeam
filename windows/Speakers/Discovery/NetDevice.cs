using System.Text.RegularExpressions;

namespace SoundBeam.Speakers.Discovery;

/// <summary>The ways SoundBeam can reach a network speaker, best first when a speaker offers several.</summary>
public enum NetProtocol { AirPlay2, AirPlay, Cast, Sonos, Heos, Dlna, AriaCast, Receiver, Live }

/// <summary>A UPnP device with an AVTransport service (DLNA renderer, Sonos player, HEOS speaker...).</summary>
public sealed record UpnpRenderer(
    string Id,
    string Name,
    string Host,
    string Manufacturer,
    string Model,
    string AvTransportUrl,
    string AvTransportType,
    string? RenderingControlUrl,
    string? RenderingControlType)
{
    public bool IsSonos => Manufacturer.Contains("Sonos", StringComparison.OrdinalIgnoreCase);
}

/// <summary>One way of reaching one receiver. <see cref="Id"/> is stable across scans.</summary>
public sealed record NetDevice(
    string Id,
    string Name,
    NetProtocol Protocol,
    string Host,
    int Port,
    IReadOnlyDictionary<string, string> Txt,
    UpnpRenderer? Renderer = null,
    string? Model = null)
{
    public string? TxtValue(string key) => Txt.TryGetValue(key, out string? v) ? v : null;
}

/// <summary>
/// One physical speaker as the user sees it. A Sonos Move can be reachable over AirPlay 2 and over
/// Sonos's own protocol; a Denon receiver over AirPlay, HEOS and DLNA. It is listed once, connected
/// the best way by default, and the user can pick another way if that one misbehaves.
/// </summary>
/// <param name="Id">The id its settings are kept under: "net:" and the address it was first seen at.</param>
public sealed record NetSpeaker(string Id, string Name, IReadOnlyList<NetDevice> Options)
{
    public NetDevice Choose(string? preferredDeviceId) =>
        Options.FirstOrDefault(o => o.Id == preferredDeviceId) ?? Options[0];

    public bool IsTv => Options.Any(o => o.Protocol == NetProtocol.Receiver
        || (o.Model ?? "").Contains("TV", StringComparison.Ordinal)
        || o.Name.Contains("TV", StringComparison.Ordinal));
}

public static class NetSpeakers
{
    private static readonly NetProtocol[] DefaultOrder =
    {
        NetProtocol.AirPlay2, NetProtocol.Cast, NetProtocol.Sonos, NetProtocol.Heos,
        NetProtocol.AirPlay, NetProtocol.Receiver, NetProtocol.AriaCast, NetProtocol.Dlna, NetProtocol.Live,
    };

    private static readonly NetProtocol[] NameOrder =
    {
        NetProtocol.AirPlay2, NetProtocol.AirPlay, NetProtocol.Cast, NetProtocol.Heos,
        NetProtocol.Receiver, NetProtocol.AriaCast, NetProtocol.Sonos, NetProtocol.Dlna, NetProtocol.Live,
    };

    public static string GroupKey(NetDevice d) =>
        d.Protocol == NetProtocol.Cast && d.Port != 8009 ? $"{d.Host}:{d.Port}" : d.Host;

    /// <param name="idOf">The id of the speaker at an address, for one that's known already.</param>
    public static List<NetSpeaker> Group(IEnumerable<NetDevice> devices, Func<string, string?>? idOf = null) =>
        devices.GroupBy(GroupKey).Select(g =>
        {
            var sorted = g.OrderBy(d => Array.IndexOf(DefaultOrder, d.Protocol)).ToList();
            string name = g.OrderBy(d => Array.IndexOf(NameOrder, d.Protocol)).First().Name;
            return new NetSpeaker(idOf?.Invoke(g.Key) ?? "net:" + g.Key, CleanName(name), sorted);
        }).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Sonos UPnP names look like "192.168.1.20 - Sonos Move 2 - RINCON_..."; keep the readable part.</summary>
    public static string CleanName(string n)
    {
        string[] parts = n.Split(" - ").Select(p => p.Trim()).ToArray();
        if (parts.Length >= 2 && Regex.IsMatch(parts[0], "^[0-9.]+$")) return parts[1];
        return n;
    }

    public static string Title(NetProtocol p) => p switch
    {
        NetProtocol.AirPlay2 => "AirPlay 2",
        NetProtocol.AirPlay => "AirPlay",
        NetProtocol.Cast => "Chromecast",
        NetProtocol.Sonos => "Sonos",
        NetProtocol.Heos => "HEOS",
        NetProtocol.Dlna => "DLNA",
        NetProtocol.AriaCast => "AriaCast",
        NetProtocol.Receiver => "SoundBeam Receiver",
        NetProtocol.Live => "SoundBeam Live",
        _ => p.ToString(),
    };

    public static bool IsAirPlay(NetProtocol p) => p is NetProtocol.AirPlay or NetProtocol.AirPlay2;
}
