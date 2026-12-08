using SoundBeam.Speakers.Discovery;

namespace SoundBeam.Speakers.Streaming;

/// <summary>Plain DLNA / UPnP renderer: pulls the lossless WAV stream.</summary>
public sealed class DlnaOutput(NetDevice device) : NetOutput(device)
{
    private readonly UpnpRenderer _r = device.Renderer ?? throw new ArgumentException("No UPnP description");
    private volatile bool _started;

    protected override void Start()
    {
        // Lossless WAV first; some renderers (LG TVs among them) won't play an endless WAV, so try AAC next.
        string url = Session.WavUrlFor(Device.Host);
        try
        {
            Upnp.SetUriAndPlay(_r, url, Upnp.Didl(SongTitle, Session.Song?.Artist, url, "audio/wav", Session.ArtworkUrlFor(Device.Host), sonosRadio: false));
        }
        catch (Exception wav) when (Session.CanEncodeAac && !Stopping)
        {
            Session.Log($"{Device.Name}: WAV refused ({wav.Message}); trying AAC");
            string aac = Session.AacUrlFor(Device.Host);
            try
            {
                Upnp.SetUriAndPlay(_r, aac, Upnp.Didl(SongTitle, Session.Song?.Artist, aac, "audio/aac", Session.ArtworkUrlFor(Device.Host), sonosRadio: false));
            }
            catch (Exception e2)
            {
                throw new IOException($"WAV ({wav.Message}), AAC ({e2.Message})");
            }
        }
        _started = true;
    }

    protected override void ApplyVolume(int percent) => Upnp.SetVolume(_r, percent);

    protected override void Stop()
    {
        if (_started) Upnp.Stop(_r);
    }
}

/// <summary>
/// Sonos: plays the AAC stream as an internet radio station (x-rincon-mp3radio), which Sonos
/// buffers well; the title is delivered as ICY StreamTitle metadata.
/// </summary>
public sealed class SonosOutput(NetDevice device) : NetOutput(device)
{
    private readonly UpnpRenderer _r = device.Renderer ?? throw new ArgumentException("No UPnP description");
    private volatile bool _started;

    protected override void Start()
    {
        if (!Session.CanEncodeAac) throw new IOException("this PC has no AAC encoder");
        string uri = Session.AacUrlFor(Device.Host).Replace("http://", "x-rincon-mp3radio://");
        try
        {
            Upnp.SetUriAndPlay(_r, uri, Upnp.Didl(Session.Options.SenderName, null, uri, "audio/aac", Session.ArtworkUrlFor(Device.Host), sonosRadio: true));
        }
        catch (IOException ex) when (ex.Message.Contains("800"))
        {
            throw new IOException("this speaker is grouped - pick the group's main speaker instead");
        }
        _started = true;
    }

    protected override void ApplyVolume(int percent) => Upnp.SetVolume(_r, percent);

    protected override void Stop()
    {
        if (_started) Upnp.Stop(_r);
    }
}

/// <summary>Denon / Marantz HEOS via the HEOS CLI "play_stream" command.</summary>
public sealed class HeosOutput(NetDevice device) : NetOutput(device)
{
    private readonly long _pid = long.TryParse(device.TxtValue("pid"), out long p) ? p : throw new ArgumentException("No HEOS player id");
    private HeosClient? _client;

    protected override void Start()
    {
        if (!Session.CanEncodeAac) throw new IOException("this PC has no AAC encoder");
        var c = new HeosClient(Device.Host).Connect();
        _client = c;
        c.PlayStream(_pid, Session.AacUrlFor(Device.Host));
    }

    protected override void ApplyVolume(int percent) => _client?.SetVolume(_pid, percent);

    protected override void Stop()
    {
        HeosClient? c = _client;
        _client = null;
        if (c == null) return;
        try { c.Stop(_pid); } catch { }
        c.Dispose();
    }
}

/// <summary>Google Cast: Default Media Receiver playing the AAC stream as a live stream.</summary>
public sealed class CastOutput(NetDevice device) : NetOutput(device)
{
    private CastClient? _client;

    protected override void Start()
    {
        if (!Session.CanEncodeAac) throw new IOException("this PC has no AAC encoder");
        var c = new CastClient(Device.Host, Device.Port);
        c.Closed += () =>
        {
            if (!Stopping) SetState(OutputState.Failed, "disconnected by the Chromecast");
        };
        c.Connect();
        _client = c;
        c.Load(Session.AacUrlFor(Device.Host), "audio/aac", SongTitle, Session.Song?.Artist, Session.ArtworkUrlFor(Device.Host));
    }

    protected override void ApplyVolume(int percent) => _client?.SetVolume(percent);

    protected override void Stop()
    {
        _client?.Stop();
        _client = null;
    }
}
