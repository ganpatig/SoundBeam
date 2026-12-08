using System.Collections.Concurrent;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Discovery;

namespace SoundBeam.Speakers.Streaming;

/// <summary>What a <see cref="NetworkSession"/> needs from the app.</summary>
public sealed class NetworkSessionOptions
{
    /// <summary>The clock block times are expressed in (seconds; monotonic).</summary>
    public required Func<double> Clock { get; init; }

    /// <summary>Creates an AAC encoder; null when the system has none (then only WAV, AirPlay and Live work).</summary>
    public Func<IAacEncoder>? AacEncoderFactory { get; init; }

    /// <summary>This PC's long-term AirPlay identity (persisted by the app).</summary>
    public required PairingIdentity Identity { get; init; }

    public Func<string, PairedAccessory?> LoadPairing { get; init; } = _ => null;
    public Action<string, PairedAccessory?> SavePairing { get; init; } = (_, _) => { };

    /// <summary>Asks the user for the PIN a receiver shows on screen; null if they cancel. Called on a background thread.</summary>
    public Func<NetDevice, string?>? AskPin { get; init; }

    /// <summary>Whether a receiver that wants a PIN may show one now (not while reconnecting on its own: the user isn't
    /// looking, and a PIN popping up on the TV would only puzzle them).</summary>
    public Func<NetDevice, bool> MayAskPin { get; init; } = _ => true;

    /// <summary>The name receivers show (Live, AirPlay).</summary>
    public string SenderName { get; init; } = "SoundBeam";

    /// <summary>How far ahead of playback AirPlay audio is sent: enough to ride out Wi-Fi hiccups.</summary>
    public double AirPlayBufferSeconds { get; init; } = 0.5;

    public int HttpPort { get; init; } = 8765;

    /// <summary>Where the stream server listens: every network (speakers fetch from it), or only this PC (tests).</summary>
    public System.Net.IPAddress HttpBind { get; init; } = System.Net.IPAddress.Any;

    public Action<string>? Log { get; init; }
}

/// <summary>
/// Everything that exists while audio goes to network speakers: the HTTP stream server, the shared
/// AirPlay timeline and the set of outputs. Outputs can be added and removed at any time.
/// Audio comes in through <see cref="Write"/> as timestamped 44.1 kHz stereo blocks.
/// </summary>
public sealed class NetworkSession : IDisposable
{
    private readonly NetworkSessionOptions _options;
    private readonly ConcurrentDictionary<string, NetOutput> _outputs = new();
    private readonly object _gate = new();
    private HttpStreamServer? _http;
    private AirPlayTimeline? _airPlay;
    private int _httpPort;
    private volatile bool _disposed;

    public NetworkSession(NetworkSessionOptions options) => _options = options;

    public NetworkSessionOptions Options => _options;

    /// <summary>The port speakers fetch the stream from. The server starts on first use: AirPlay and Live speakers
    /// never need it, and a listening socket is what makes Windows' firewall ask.</summary>
    public int HttpPort
    {
        get
        {
            lock (_gate)
            {
                if (_http == null)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var h = new HttpStreamServer(this);
                    _httpPort = h.Start(_options.HttpPort);
                    Volatile.Write(ref _http, h);
                    Log($"Network session: HTTP on port {_httpPort}");
                }
                return _httpPort;
            }
        }
    }

    /// <summary>The shared AirPlay timeline, made when the first AirPlay speaker joins.</summary>
    public AirPlayTimeline AirPlay
    {
        get
        {
            lock (_gate)
            {
                if (_airPlay == null)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var t = new AirPlayTimeline(this, _options.AirPlayBufferSeconds);
                    Volatile.Write(ref _airPlay, t);
                    Log($"Network session: AirPlay timing {t.TimingPort}, control {t.ControlPort}");
                }
                return _airPlay;
            }
        }
    }

    /// <summary>The AirPlay timeline if an AirPlay speaker has started one (for stopping, which mustn't start it).</summary>
    internal AirPlayTimeline? AirPlayIfStarted => Volatile.Read(ref _airPlay);

    public double Now => _options.Clock();

    /// <summary>The playing song, if the app knows it.</summary>
    public NowPlaying? Song { get; private set; }

    /// <summary>ICY / receiver title: "Artist - Title", or SoundBeam.</summary>
    public string Title => Song?.DisplayTitle is { Length: > 0 } t ? t : _options.SenderName;

    public byte[]? ArtworkJpeg => Song?.ArtJpeg;

    /// <summary>Where speakers on the network can fetch the cover (null when there is none).</summary>
    public string? ArtworkUrlFor(string host) =>
        Song?.ArtJpeg is { } art ? $"http://{LocalNetwork.LocalAddressFor(host)}:{HttpPort}/artwork.jpg?v={art.Length}" : null;

    /// <summary>A new song (or new position): tells every output that shows song info.</summary>
    public void SetSong(NowPlaying? song)
    {
        Song = song;
        if (song == null) return;
        foreach (NetOutput o in _outputs.Values) try { o.OnSong(song); } catch (Exception e) { Log($"{o.Device.Name}: song info: {e.Message}"); }
    }

    public bool CanEncodeAac => _options.AacEncoderFactory != null;

    public IAacEncoder? CreateAacEncoder()
    {
        try
        {
            return _options.AacEncoderFactory?.Invoke();
        }
        catch (Exception ex)
        {
            Log("AAC encoder unavailable: " + ex.Message);
            return null;
        }
    }

    public void Log(string message) => _options.Log?.Invoke(message);

    public string WavUrlFor(string host) => $"http://{LocalNetwork.LocalAddressFor(host)}:{HttpPort}/stream.wav";
    public string AacUrlFor(string host) => $"http://{LocalNetwork.LocalAddressFor(host)}:{HttpPort}/stream.aac";

    public IReadOnlyCollection<NetOutput> Outputs => _outputs.Values.ToList();

    /// <summary>The ids of the speakers that have an output.</summary>
    public IReadOnlyCollection<string> SpeakerIds => _outputs.Keys.ToList();

    public NetOutput? Output(string speakerId) => _outputs.GetValueOrDefault(speakerId);

    internal NetOutput? OutputForHost(string host) => _outputs.Values.FirstOrDefault(o => o.Device.Host == host || o.FetchesFrom(host));

    /// <summary>Creates the right output for <paramref name="device"/> and connects it in the background.</summary>
    /// <param name="speakerId">The id the app knows the speaker by.</param>
    public NetOutput Add(string speakerId, NetDevice device, int volume, double delaySeconds)
    {
        if (_outputs.TryGetValue(speakerId, out NetOutput? existing)) return existing;
        NetOutput o = Create(device);
        o.Attach(this);
        o.Volume = volume;
        o.DelaySeconds = delaySeconds;
        _outputs[speakerId] = o;
        Task.Run(o.Run);
        return o;
    }

    public void Remove(string speakerId)
    {
        if (_outputs.TryRemove(speakerId, out NetOutput? o)) Task.Run(o.Shutdown);
    }

    private static NetOutput Create(NetDevice d) => d.Protocol switch
    {
        NetProtocol.AirPlay or NetProtocol.AirPlay2 => new AirPlayOutput(d),
        NetProtocol.Cast => new CastOutput(d),
        NetProtocol.Sonos => new SonosOutput(d),
        NetProtocol.Heos => new HeosOutput(d),
        NetProtocol.Dlna => new DlnaOutput(d),
        NetProtocol.Receiver when d.TxtValue("live") == "1" => new LiveOutput(d),
        NetProtocol.Receiver or NetProtocol.AriaCast => new AriaCastOutput(d),
        NetProtocol.Live => new LiveOutput(d),
        _ => throw new NotSupportedException(d.Protocol.ToString()),
    };

    /// <summary>New audio: 44.1 kHz interleaved stereo; <paramref name="captureTime"/> is when its first frame was captured.</summary>
    public void Write(PcmBlock block)
    {
        if (_disposed) return;
        Volatile.Read(ref _airPlay)?.Write(block);
        Volatile.Read(ref _http)?.Push(block);
        foreach (NetOutput o in _outputs.Values) o.OnBlock(block);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var all = _outputs.Values.ToList();
        _outputs.Clear();
        // Give receivers a moment to take TEARDOWN / Stop.
        Task.WaitAll(all.Select(o => Task.Run(o.Shutdown)).ToArray(), TimeSpan.FromSeconds(3));
        lock (_gate)
        {
            _http?.Dispose();
            _airPlay?.Dispose();
        }
    }
}
