using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace SoundBeam.Speakers.Discovery;

public sealed record SsdpResult(List<UpnpRenderer> Renderers, List<string> HeosHosts);

/// <summary>Finds UPnP renderers, Sonos players and HEOS hubs via SSDP multicast.</summary>
public static class Ssdp
{
    private static readonly string[] Targets =
    {
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:schemas-upnp-org:device:ZonePlayer:1",
        "urn:schemas-denon-com:device:ACT-Denon:1",
    };

    /// <param name="found">Told about each device as soon as its description is read.</param>
    public static SsdpResult Scan(TimeSpan timeout, CancellationToken cancel = default, Action<UpnpRenderer>? found = null)
    {
        var locations = new List<(string Url, IPAddress From)>();
        var reading = new List<Task<UpnpRenderer?>>();
        var heos = new List<string>();
        var senders = LocalNetwork.OpenSockets(broadcast: false);
        try
        {
            var group = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
            for (int round = 0; round < 2; round++)
            {
                foreach (string st in Targets)
                {
                    byte[] msg = Encoding.ASCII.GetBytes(
                        "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 2\r\n" +
                        $"ST: {st}\r\n\r\n");
                    foreach (var (_, s) in senders)
                    {
                        try { s.SendTo(msg, group); } catch { }
                    }
                }
            }
            LocalNetwork.Receive(senders.Select(s => s.Socket).ToList(), timeout, (d, from) =>
            {
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in Encoding.UTF8.GetString(d).Split('\n'))
                {
                    int i = line.IndexOf(':');
                    if (i > 0) headers[line[..i].Trim()] = line[(i + 1)..].Trim();
                }
                string st = headers.GetValueOrDefault("ST") ?? "";
                lock (locations)
                {
                    if (st.Contains("ACT-Denon", StringComparison.OrdinalIgnoreCase))
                    {
                        string h = from.Address.ToString();
                        if (!heos.Contains(h)) heos.Add(h);
                    }
                    else if (headers.TryGetValue("LOCATION", out string? loc) && !locations.Any(l => l.Url == loc))
                    {
                        locations.Add((loc, from.Address));
                        IPAddress who = from.Address;
                        reading.Add(Task.Run(() =>
                        {
                            UpnpRenderer? r = IsFrom(loc, who) ? Describe(loc) : null;
                            if (r != null) found?.Invoke(r);
                            return r;
                        }));
                    }
                }
            }, cancel);
        }
        finally
        {
            foreach (var (_, s) in senders) s.Dispose();
        }

        var renderers = Task.WhenAll(reading).GetAwaiter().GetResult().Where(r => r != null).Select(r => r!)
            .GroupBy(r => r.Id).Select(g => g.First()).ToList();
        return new SsdpResult(renderers, heos);
    }

    /// <summary>Descriptions are a few KB; anything bigger isn't one. A redirect would lead somewhere else than the speaker.</summary>
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(3), MaxResponseContentBufferSize = 256 * 1024 };

    /// <summary>
    /// Whether a description's address is the device that answered. Anything on the network can answer a search, and its
    /// answer mustn't make this PC fetch from, or send commands to, some other machine.
    /// </summary>
    internal static bool IsFrom(string location, IPAddress from)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out Uri? u) || u.Scheme != Uri.UriSchemeHttp) return false;
        if (IPAddress.TryParse(u.Host, out IPAddress? ip)) return ip.Equals(from);
        try { return Dns.GetHostAddresses(u.Host).Any(a => a.Equals(from)); }
        catch { return false; }
    }

    public static UpnpRenderer? Describe(string location)
    {
        try
        {
            string xml = Http.GetStringAsync(location).GetAwaiter().GetResult();
            return Parse(xml, location);
        }
        catch
        {
            return null;
        }
    }

    internal static UpnpRenderer? Parse(string xml, string location)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        XDocument doc = XDocument.Load(reader);
        string? First(string tag) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == tag)?.Value.Trim();

        string name = First("friendlyName") ?? "Unknown device";
        string udn = First("UDN") ?? location;
        (string Url, string Type)? av = null, rc = null;
        var baseUri = new Uri(location);
        foreach (XElement service in doc.Descendants().Where(e => e.Name.LocalName == "service"))
        {
            string? type = service.Elements().FirstOrDefault(e => e.Name.LocalName == "serviceType")?.Value.Trim();
            string? ctl = service.Elements().FirstOrDefault(e => e.Name.LocalName == "controlURL")?.Value.Trim();
            if (type == null || ctl == null) continue;
            var url = new Uri(baseUri, ctl);
            if (url.Scheme != Uri.UriSchemeHttp || !url.Host.Equals(baseUri.Host, StringComparison.OrdinalIgnoreCase)) continue;
            string abs = url.ToString();
            if (type.Contains(":AVTransport:") && av == null) av = (abs, type);
            if (type.Contains(":RenderingControl:") && rc == null) rc = (abs, type);
        }
        if (av == null) return null;
        return new UpnpRenderer(udn, name, baseUri.Host, First("manufacturer") ?? "", First("modelName") ?? "",
            av.Value.Url, av.Value.Type, rc?.Url, rc?.Type);
    }
}

/// <summary>Minimal UPnP AVTransport / RenderingControl client.</summary>
public static class Upnp
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 256 * 1024 };

    /// <summary>Questions are answered at once or not at all; a speaker that went away mustn't hold up the next one.</summary>
    private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);

    public static void SetUriAndPlay(UpnpRenderer r, string uri, string metadata)
    {
        // A renderer still busy with an earlier stream refuses a new one (UPnP 701); stop it first.
        try { Stop(r); } catch { }
        Soap(r.AvTransportUrl, r.AvTransportType, "SetAVTransportURI",
            [("InstanceID", "0"), ("CurrentURI", uri), ("CurrentURIMetaData", metadata)]);
        Soap(r.AvTransportUrl, r.AvTransportType, "Play", [("InstanceID", "0"), ("Speed", "1")]);
    }

    public static string Didl(string title, string? artist, string url, string mime, string? artUrl, bool sonosRadio)
    {
        string cls = sonosRadio ? "object.item.audioItem.audioBroadcast" : "object.item.audioItem.musicTrack";
        return "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" " +
            "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
            "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" " +
            "xmlns:r=\"urn:schemas-rinconnetworks-com:metadata-1-0/\">" +
            $"<item id=\"soundbeam\" parentID=\"0\" restricted=\"1\"><dc:title>{Esc(title)}</dc:title>" +
            (artist != null ? $"<dc:creator>{Esc(artist)}</dc:creator><upnp:artist>{Esc(artist)}</upnp:artist>" : "") +
            (artUrl != null ? $"<upnp:albumArtURI>{Esc(artUrl)}</upnp:albumArtURI>" : "") +
            $"<upnp:class>{cls}</upnp:class>" +
            (sonosRadio ? "<desc id=\"cdudn\" nameSpace=\"urn:schemas-rinconnetworks-com:metadata-1-0/\">SA_RINCON65031_</desc>" : "") +
            $"<res protocolInfo=\"http-get:*:{mime}:*\">{Esc(url)}</res></item></DIDL-Lite>";
    }

    public static void Stop(UpnpRenderer r) => Soap(r.AvTransportUrl, r.AvTransportType, "Stop", [("InstanceID", "0")]);

    /// <summary>Stops our own stream, which has <paramref name="key"/> in its address. What another app plays there by now goes on.</summary>
    public static void StopOurs(UpnpRenderer r, string key)
    {
        string? uri = null;
        try { uri = Value(Soap(r.AvTransportUrl, r.AvTransportType, "GetMediaInfo", [("InstanceID", "0")], AskTimeout), "CurrentURI"); }
        catch (Exception e) when (e is IOException or HttpRequestException or TaskCanceledException) { } // it can't say
        if (string.IsNullOrEmpty(uri) || uri.Contains(key)) Stop(r);
    }

    public static void SetVolume(UpnpRenderer r, int volume)
    {
        if (r.RenderingControlUrl == null || r.RenderingControlType == null) return;
        Soap(r.RenderingControlUrl, r.RenderingControlType, "SetVolume",
            [("InstanceID", "0"), ("Channel", "Master"), ("DesiredVolume", Math.Clamp(volume, 0, 100).ToString())]);
    }

    /// <summary>The speaker's own volume, 0-100 (0 while it's muted); null if it has no volume control.</summary>
    public static int? GetVolume(UpnpRenderer r)
    {
        if (r.RenderingControlUrl == null || r.RenderingControlType == null) return null;
        (string, string)[] which = [("InstanceID", "0"), ("Channel", "Master")];
        if (Value(Soap(r.RenderingControlUrl, r.RenderingControlType, "GetVolume", which, AskTimeout), "CurrentVolume") is not { } v
            || !int.TryParse(v, out int volume)) return null;
        bool muted = false;
        try { muted = Value(Soap(r.RenderingControlUrl, r.RenderingControlType, "GetMute", which, AskTimeout), "CurrentMute") is "1" or "true" or "True"; }
        catch (IOException) { } // no mute
        if (muted) Muted[r.RenderingControlUrl] = true; else Muted.TryRemove(r.RenderingControlUrl, out _);
        return muted ? 0 : Math.Clamp(volume, 0, 100);
    }

    /// <summary>Speakers last seen muted (by RenderingControl address): setting a volume takes that mute off.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Muted = new();

    /// <summary>Sets the volume and, for anything but 0, takes the mute off: else turning a muted speaker up does nothing.</summary>
    public static void SetVolumeAndUnmute(UpnpRenderer r, int volume)
    {
        SetVolume(r, volume);
        if (volume > 0 && r.RenderingControlUrl is { } url && Muted.TryRemove(url, out _))
            Soap(url, r.RenderingControlType!, "SetMute", [("InstanceID", "0"), ("Channel", "Master"), ("DesiredMute", "0")], AskTimeout);
    }

    /// <summary>What the speaker does now ("PLAYING", "STOPPED"…) and the address of what it plays.</summary>
    public static (string State, string Uri) Playing(UpnpRenderer r)
    {
        string state = Value(Soap(r.AvTransportUrl, r.AvTransportType, "GetTransportInfo", [("InstanceID", "0")], AskTimeout), "CurrentTransportState") ?? "";
        string uri = "";
        try { uri = Value(Soap(r.AvTransportUrl, r.AvTransportType, "GetMediaInfo", [("InstanceID", "0")], AskTimeout), "CurrentURI") ?? ""; }
        catch (IOException) { }
        return (state, uri);
    }

    /// <summary>The title it plays now ("Playing" when it doesn't say), or null when it isn't playing.</summary>
    public static string? NowPlaying(UpnpRenderer r)
    {
        if (Value(Soap(r.AvTransportUrl, r.AvTransportType, "GetTransportInfo", [("InstanceID", "0")], AskTimeout), "CurrentTransportState") is not "PLAYING") return null;
        string? title = null;
        try
        {
            // The metadata is XML inside the reply's XML.
            if (Value(Soap(r.AvTransportUrl, r.AvTransportType, "GetPositionInfo", [("InstanceID", "0")], AskTimeout), "TrackMetaData") is { Length: > 0 } meta)
                title = Value(meta, "title");
        }
        catch (IOException) { }
        return title is { Length: > 0 and < 200 } t ? t : "something";
    }

    /// <summary>The text of the first <paramref name="tag"/> in a reply, whatever its prefix.</summary>
    internal static string? Value(string xml, string tag) =>
        Regex.Match(xml, $@"<(?:\w+:)?{tag}(?:\s[^>]*)?>([^<]*)<") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value.Trim()) : null;

    private static string Soap(string url, string serviceType, string action, (string Key, string Value)[] args, TimeSpan? timeout = null)
    {
        var body = new StringBuilder();
        body.Append("<?xml version=\"1.0\" encoding=\"utf-8\"?>");
        body.Append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ");
        body.Append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
        body.Append($"<u:{action} xmlns:u=\"{serviceType}\">");
        foreach (var (k, v) in args) body.Append($"<{k}>{Esc(v)}</{k}>");
        body.Append($"</u:{action}></s:Body></s:Envelope>");

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        req.Content = new StringContent(body.ToString(), Encoding.UTF8);
        req.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse("text/xml; charset=\"utf-8\"");
        req.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");
        using var cts = new CancellationTokenSource(timeout ?? Timeout.InfiniteTimeSpan);
        using HttpResponseMessage resp = Send(req, cts.Token, action);
        if (!resp.IsSuccessStatusCode)
        {
            string err = "";
            try { err = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(); } catch { }
            string? code = Regex.Match(err, @"<errorCode>(\d+)</errorCode>") is { Success: true } m ? m.Groups[1].Value : null;
            throw new IOException($"{action} failed (HTTP {(int)resp.StatusCode}{(code != null ? ", UPnP error " + code : "")})");
        }
        return resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
    }

    private static HttpResponseMessage Send(HttpRequestMessage req, CancellationToken cancel, string action)
    {
        try { return Http.Send(req, cancel); }
        catch (OperationCanceledException) { throw new IOException($"{action}: no answer"); }
        catch (HttpRequestException e) { throw new IOException($"{action}: {e.Message}", e); }
    }

    public static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&apos;");
}
