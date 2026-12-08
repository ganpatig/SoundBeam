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

    public static SsdpResult Scan(TimeSpan timeout, CancellationToken cancel = default)
    {
        var locations = new List<string>();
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
                    else if (headers.TryGetValue("LOCATION", out string? loc) && !locations.Contains(loc))
                    {
                        locations.Add(loc);
                    }
                }
            }, cancel);
        }
        finally
        {
            foreach (var (_, s) in senders) s.Dispose();
        }

        var renderers = locations.AsParallel().Select(Describe).Where(r => r != null).Select(r => r!)
            .GroupBy(r => r.Id).Select(g => g.First()).ToList();
        return new SsdpResult(renderers, heos);
    }

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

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
            string abs = new Uri(baseUri, ctl).ToString();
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
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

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

    public static void SetVolume(UpnpRenderer r, int volume)
    {
        if (r.RenderingControlUrl == null || r.RenderingControlType == null) return;
        Soap(r.RenderingControlUrl, r.RenderingControlType, "SetVolume",
            [("InstanceID", "0"), ("Channel", "Master"), ("DesiredVolume", Math.Clamp(volume, 0, 100).ToString())]);
    }

    private static void Soap(string url, string serviceType, string action, (string Key, string Value)[] args)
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
        using HttpResponseMessage resp = Http.Send(req);
        if (!resp.IsSuccessStatusCode)
        {
            string err = "";
            try { err = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult(); } catch { }
            string? code = Regex.Match(err, @"<errorCode>(\d+)</errorCode>") is { Success: true } m ? m.Groups[1].Value : null;
            throw new IOException($"{action} failed (HTTP {(int)resp.StatusCode}{(code != null ? ", UPnP error " + code : "")})");
        }
    }

    public static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")
        .Replace("\"", "&quot;").Replace("'", "&apos;");
}
