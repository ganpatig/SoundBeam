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

    /// <summary>The same speaker's UPnP side (Sonos, many TVs and AV receivers), which can say its volume; null if it has none.</summary>
    public Func<NetDevice, UpnpRenderer?> Twin { get; init; } = _ => null;

    /// <summary>An AirPlay 2 speaker that only played over AirPlay 1 before: it's asked that way at once.</summary>
    public Func<NetDevice, bool> NeedsAirPlay1 { get; init; } = _ => false;
    public Action<NetDevice> NoteAirPlay1 { get; init; } = _ => { };

    /// <summary>An AirPlay speaker's buttons or remote were used; the number is the volume for <see cref="RemoteAction.SetVolume"/>.</summary>
    public Action<NetOutput, RemoteAction, int>? Remote { get; init; }

    /// <summary>How long after the sound that comes now its picture shows on this PC (ms), or null while that isn't known.</summary>
    public Func<int?> PictureDue { get; init; } = () => null;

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
    /// <summary>The rate of the audio every output gets (<see cref="PcmBlock"/>).</summary>
    public const int Rate = 44100;

    private readonly NetworkSessionOptions _options;
    private readonly ConcurrentDictionary<string, NetOutput> _outputs = new();
    private readonly object _gate = new();
    private HttpStreamServer? _http;
    private AirPlayTimeline? _airPlay;
    private RemoteControl? _remote;
    private int _httpPort;
    private volatile bool _disposed;

    public NetworkSession(NetworkSessionOptions options)
    {
        _options = options;
        StartedAt = Now;
    }

    /// <summary>When this session began (session clock).</summary>
    public double StartedAt { get; }

    /// <summary>
    /// The secret part of the stream's address, new for every session. Only the speakers get it, so nobody else on the
    /// network can listen in on what this PC plays, and no web page open in a browser can reach the stream.
    /// </summary>
    public string Key { get; } = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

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

    /// <summary>Where AirPlay speakers send their buttons (0: not yet).</summary>
    internal int RemotePort => _remote?.Port ?? 0;

    /// <summary>Lets the AirPlay speaker at <paramref name="host"/> reach this PC with its buttons and remote.</summary>
    internal void StartRemoteControl(string host)
    {
        if (_options.Remote is not { } act) return;
        RemoteControl? r;
        lock (_gate)
        {
            if (_disposed) return;
            if (_remote == null) try
            {
                _remote = new RemoteControl(_options.Identity.PairingId, FindRemote, (o, a, v) => act(o, a, v), m => Log("AirPlay remote: " + m), _options.HttpBind);
                Log($"Network session: AirPlay remote control on port {_remote.Port}");
            }
            catch (Exception e) { Log("AirPlay remote control: " + e.Message); }
            r = _remote;
        }
        if (System.Net.IPAddress.TryParse(LocalNetwork.LocalAddressFor(host), out var local)) r?.Announce(local);
    }

    /// <summary>The AirPlay speaker at <paramref name="from"/> whose session number is <paramref name="remoteId"/>.</summary>
    private AirPlayOutput? FindRemote(System.Net.IPAddress from, string remoteId) =>
        _outputs.Values.OfType<AirPlayOutput>().FirstOrDefault(o => o.RemoteId == remoteId && from.Equals(o.RemoteAddress));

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
        Song?.ArtJpeg is { } art ? $"http://{LocalNetwork.LocalAddressFor(host)}:{HttpPort}/{Key}/artwork.jpg?v={art.Length}" : null;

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

    public string WavUrlFor(string host) => WavUrl(LocalNetwork.LocalAddressFor(host));
    public string AacUrlFor(string host) => AacUrl(LocalNetwork.LocalAddressFor(host));
    public string WavUrl(string localIp) => $"http://{localIp}:{HttpPort}/{Key}/stream.wav";
    public string AacUrl(string localIp) => $"http://{localIp}:{HttpPort}/{Key}/stream.aac";

    public IReadOnlyCollection<NetOutput> Outputs => _outputs.Values.ToList();

    /// <summary>The ids of the speakers that have an output.</summary>
    public IReadOnlyCollection<string> SpeakerIds => _outputs.Keys.ToList();

    public NetOutput? Output(string speakerId) => _outputs.GetValueOrDefault(speakerId);

    internal NetOutput? OutputForHost(string host) => _outputs.Values.FirstOrDefault(o => o.Device.Host == host || o.FetchesFrom(host));

    /// <summary>When <paramref name="host"/> last asked the stream server for anything (session clock), or -∞ if never.</summary>
    public double LastFetchBy(string host) => Volatile.Read(ref _http)?.LastRequestFrom(host) ?? double.NegativeInfinity;

    /// <summary>Creates the right output for <paramref name="device"/> and connects it in the background.</summary>
    /// <param name="speakerId">The id the app knows the speaker by.</param>
    /// <param name="delaySeconds">The speaker's own delay setting, on top of what its kind of output needs
    /// (<see cref="NetOutput.MinDelaySeconds"/>: AirPlay's buffer).</param>
    public NetOutput Add(string speakerId, NetDevice device, int volume, double delaySeconds)
    {
        if (_outputs.TryGetValue(speakerId, out NetOutput? existing)) return existing;
        NetOutput o = Create(device);
        o.Attach(this);
        o.RememberVolume(volume);
        o.DelaySeconds = o.MinDelaySeconds + delaySeconds;
        _outputs[speakerId] = o;
        Task before;
        lock (Leaving) before = Leaving.GetValueOrDefault(device.Host) ?? Task.CompletedTask;
        _ = Task.Run(async () =>
        {
            if (!before.IsCompleted) await Task.WhenAny(before, Task.Delay(TimeSpan.FromSeconds(4)));
            o.Run();
        });
        return o;
    }

    /// <summary>Stops playing there. The task ends when the speaker is free again.</summary>
    public Task Remove(string speakerId) => _outputs.TryRemove(speakerId, out NetOutput? o) ? Leave(o) : Task.CompletedTask;

    /// <summary>
    /// The speakers still being told to stop, by address, whichever session it was: the next connection to one waits its
    /// turn. A "stop" that arrives after the new "play" silences a speaker that looks as if it plays, and some speakers
    /// refuse a second connection while the first is open.
    /// </summary>
    private static readonly Dictionary<string, Task> Leaving = new();

    private static Task Leave(NetOutput o)
    {
        o.Cancel();
        string host = o.Device.Host;
        Task gone = Task.Run(o.Shutdown), all;
        lock (Leaving) Leaving[host] = all = Leaving.TryGetValue(host, out Task? before) ? Task.WhenAll(before, gone) : gone;
        _ = all.ContinueWith(_ => { lock (Leaving) if (Leaving.GetValueOrDefault(host) == all) Leaving.Remove(host); }, TaskScheduler.Default);
        return gone;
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

    /// <summary>Someone can't wait for the sound: a phone that listens to a film.</summary>
    public bool Hurry
    {
        get
        {
            foreach (var (_, o) in _outputs) if (o.InAHurry) return true;
            return false;
        }
    }

    /// <summary>The same sound for those, the moment Windows has it.</summary>
    public void WriteAtOnce(PcmBlock block)
    {
        if (_disposed) return;
        foreach (var (_, o) in _outputs) if (o.InAHurry) o.OnAtOnce(block);
    }

    private Task _told = Task.CompletedTask;

    /// <summary>Every speaker starts being told to stop. Returns at once; <see cref="Dispose"/> follows.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _told = Task.WhenAll(_outputs.Values.Select(Leave).ToList());
            _outputs.Clear();
        }
    }

    public void Dispose()
    {
        Close();
        // Give receivers a moment to take TEARDOWN / Stop.
        try { _told.Wait(TimeSpan.FromSeconds(3)); } catch (AggregateException) { }
        lock (_gate)
        {
            _http?.Dispose();
            _airPlay?.Dispose();
            _remote?.Dispose();
        }
    }
}
