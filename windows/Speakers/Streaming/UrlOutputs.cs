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

    // Its remote, its own app or another device can change the volume: UPnP only tells those who ask.
    protected override double VolumePollSeconds => 2;
    protected override int? ReadVolume() => Upnp.GetVolume(_r);
    protected override void ApplyVolume(int percent) => Upnp.SetVolumeAndUnmute(_r, percent);

    protected override void Stop()
    {
        if (!_started) return;
        _started = false;
        Upnp.StopOurs(_r, Session.Key);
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

    // The Sonos app and the speaker's buttons can change the volume: UPnP only tells those who ask.
    protected override double VolumePollSeconds => 2;
    protected override int? ReadVolume() => Upnp.GetVolume(_r);
    protected override void ApplyVolume(int percent) => Upnp.SetVolumeAndUnmute(_r, percent);

    protected override void Stop()
    {
        if (!_started) return;
        _started = false;
        Upnp.StopOurs(_r, Session.Key);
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

    protected override double VolumePollSeconds => 2;
    protected override int? ReadVolume() => _client?.GetVolume(_pid);
    protected override void ApplyVolume(int percent) => _client?.SetVolume(_pid, percent);

    protected override void Stop()
    {
        HeosClient? c = _client;
        _client = null;
        if (c == null) return;
        if (!EndedBySpeaker) try { c.Stop(_pid); } catch { }
        c.Dispose();
    }
}

/// <summary>
/// Google Cast: the Default Media Receiver plays the AAC stream as a live stream, or the lossless WAV stream when
/// the speaker can't play AAC. The speaker fetches the stream from this PC, so a speaker that never asks for it
/// points at Windows Firewall or the network.
/// </summary>
public sealed class CastOutput(NetDevice device) : NetOutput(device)
{
    private CastClient? _client;

    protected override void Start()
    {
        var c = new CastClient(Device.Host, Device.Port, m => Session.Log($"{Device.Name}: {m}"));
        c.Closed += (why, ended) =>
        {
            if (Stopping) return;
            if (ended) End(why);
            else SetState(OutputState.Failed, why);
        };
        c.VolumeChanged += v => ReportVolume(v);
        c.Connect();
        _client = c;
        double since = Session.Now;
        string? art = Session.ArtworkUrlFor(Device.Host);
        try
        {
            if (Session.CanEncodeAac)
            {
                try
                {
                    c.Load(Session.AacUrlFor(Device.Host), "audio/aac", SongTitle, Session.Song?.Artist, art);
                    return;
                }
                catch (CastException aac) when (aac.Format && !Stopping)
                {
                    Session.Log($"{Device.Name}: AAC refused ({aac.Message}); trying WAV");
                }
            }
            c.Load(Session.WavUrlFor(Device.Host), "audio/wav", SongTitle, Session.Song?.Artist, art);
        }
        catch (CastException e) when (Device.Port == 8009 && Session.LastFetchBy(Device.Host) < since)
        {
            // A single speaker fetches the stream itself (a group's leader may be another device, hence the port check).
            throw new CastException($"{e.Message}. It never asked this PC for the audio: check that Windows Firewall allows SoundBeam on this network");
        }
    }

    // Chromecasts tell everyone connected when their volume changes, so there's no need to ask more than once.
    protected override int? ReadVolume() => _client is { } c ? c.Volume ?? (c.GetStatus(TimeSpan.FromSeconds(3)) != null ? c.Volume : null) : null;
    protected override void ApplyVolume(int percent) => _client?.SetVolume(percent);

    protected override void Stop()
    {
        _client?.Stop();
        _client = null;
    }
}
