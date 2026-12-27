using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers;

/// <summary>
/// A speaker this PC isn't playing on, while the list shows it: the volume it has, what it says it plays, and a way to
/// change its volume, whoever it plays for. Through the speaker's own controls (Chromecast, Sonos and other UPnP, HEOS),
/// which need no AirPlay session, so nothing that plays there is interrupted. Chromecasts tell about every change; the
/// others are asked every 3 seconds.
/// </summary>
internal sealed class SpeakerWatch : IDisposable
{
    /// <summary>The speaker's answer may still be the volume before the one just sent for this long.</summary>
    private const double Echo = 1.5;

    private readonly string _key;
    private readonly NetDevice? _cast, _heos;
    private readonly UpnpRenderer? _upnp;
    private readonly Action _changed;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private CastClient? _castClient;
    private int? _volume, _pending;
    private bool _sending;
    private double _sentAt = double.NegativeInfinity;
    private string? _doing;

    private SpeakerWatch(NetSpeaker g, NetDevice? cast, UpnpRenderer? upnp, NetDevice? heos, Action changed)
    {
        _key = KeyOf(g);
        _cast = cast;
        _upnp = upnp;
        _heos = heos;
        _changed = changed;
        new Thread(Run) { IsBackground = true, Name = "Watching " + g.Name }.Start();
    }

    /// <summary>Null when nothing on the speaker can say or change its volume without playing on it (AirPlay alone can't).</summary>
    public static SpeakerWatch? For(NetSpeaker g, Action changed)
    {
        NetDevice? cast = g.Options.FirstOrDefault(o => o.Protocol == NetProtocol.Cast);
        UpnpRenderer? upnp = g.Options.Select(o => o.Renderer).FirstOrDefault(r => r?.RenderingControlUrl != null);
        NetDevice? heos = g.Options.FirstOrDefault(o => o.Protocol == NetProtocol.Heos && long.TryParse(o.TxtValue("pid"), out _));
        return cast == null && upnp == null && heos == null ? null : new SpeakerWatch(g, cast, upnp, heos, changed);
    }

    /// <summary>It still watches the same speaker at the same addresses.</summary>
    public bool Watches(NetSpeaker g) => KeyOf(g) == _key;

    private static string KeyOf(NetSpeaker g) => string.Join("|", g.Options.Select(o => $"{o.Id}@{o.Host}:{o.Port}"));

    /// <summary>0-100 (0 while muted), or null while the speaker hasn't said.</summary>
    public int? Volume { get { lock (_gate) return _volume; } }

    /// <summary>What it plays for someone else, in its own words, or null.</summary>
    public string? Doing { get { lock (_gate) return _doing; } }

    private static double Now => Environment.TickCount64 / 1000.0;

    private void Show(int? volume, string? doing)
    {
        lock (_gate)
        {
            if (volume is { } v && (_pending != null || Now - _sentAt < Echo)) volume = _volume;
            if (volume == _volume && doing == _doing) return;
            _volume = volume;
            _doing = doing;
        }
        _changed();
    }

    private void Run()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                if (_cast != null) WatchCast(_cast);
                else if (_upnp != null) Show(Upnp.GetVolume(_upnp), Upnp.NowPlaying(_upnp));
                else if (_heos != null) AskHeos(_heos);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                Show(null, null); // it doesn't answer: no volume to show
            }
            _stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(3));
        }
    }

    private void WatchCast(NetDevice d)
    {
        var c = new CastClient(d.Host, d.Port);
        using var closed = new ManualResetEventSlim();
        c.Closed += (_, _) => closed.Set();
        c.VolumeChanged += v => Show(v, Words(c));
        try
        {
            c.Connect();
            _castClient = c;
            if (c.GetStatus(TimeSpan.FromSeconds(5)) == null) return;
            while (!closed.Wait(2000, _stop.Token)) Show(c.Volume, Words(c));
        }
        finally
        {
            _castClient = null;
            c.Close(); // never Stop: what plays there belongs to someone else
        }
    }

    private static string? Words(CastClient c) => c.Running is { } r ? (r.Text.Length > 0 ? r.Text : r.App) : null;

    private void AskHeos(NetDevice d)
    {
        using var c = new HeosClient(d.Host).Connect();
        Show(c.GetVolume(long.Parse(d.TxtValue("pid")!)), null);
    }

    /// <summary>Changes the speaker's volume. Values are sent one after another; a newer one replaces one not sent yet.</summary>
    public void Set(int volume)
    {
        lock (_gate)
        {
            _volume = _pending = Math.Clamp(volume, 0, 100);
            _sentAt = Now;
            if (_sending) return;
            _sending = true;
        }
        Task.Run(() =>
        {
            while (true)
            {
                int v;
                lock (_gate)
                {
                    if (_pending is not { } next || _stop.IsCancellationRequested)
                    {
                        _sending = false;
                        return;
                    }
                    v = next;
                    _pending = null;
                }
                try { Send(v); }
                catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or ObjectDisposedException or InvalidOperationException)
                {
                    Log.Write("speakers: volume: " + e.Message);
                }
                lock (_gate) _sentAt = Now;
                Thread.Sleep(30);
            }
        });
    }

    private void Send(int v)
    {
        if (_cast != null) (_castClient ?? throw new IOException("not connected to the Chromecast")).SetVolume(v);
        else if (_upnp != null) Upnp.SetVolumeAndUnmute(_upnp, v);
        else if (_heos != null)
        {
            using var c = new HeosClient(_heos.Host).Connect();
            c.SetVolume(long.Parse(_heos.TxtValue("pid")!), v);
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _castClient?.Close();
    }
}
