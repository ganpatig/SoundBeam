using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SoundBeam.Speakers.Streaming;

/// <summary>A Chromecast turned the stream down or stopped playing it; the message says why in plain words.</summary>
public sealed class CastException(string message, bool format = false) : IOException(message)
{
    /// <summary>The speaker got the stream but can't play this kind of audio, so another format may work.</summary>
    public bool Format { get; } = format;
}

/// <summary>
/// Google Cast v2 sender: TLS to port 8009, length-prefixed CastMessage protobufs carrying JSON.
/// Launches the Default Media Receiver, loads the live stream URL and waits until the speaker plays it.
/// Then it keeps watching, so a stream the speaker can't play, a stream that drops, and the speaker being
/// stopped or taken over by another app are each reported with the reason instead of going quiet.
/// </summary>
public sealed class CastClient(string host, int port, Action<string>? log = null)
{
    public const string DefaultMediaReceiver = "CC1AD845";
    private const string Sender = "sender-0";
    private const string Receiver = "receiver-0";
    private const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    private const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string NsMedia = "urn:x-cast:com.google.cast.media";

    /// <summary>How long a speaker may take to start playing a stream it was given.</summary>
    public static TimeSpan LoadTimeout { get; set; } = TimeSpan.FromSeconds(20);

    private readonly TcpClient _tcp = new();
    private readonly object _writeGate = new();
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _launched = new(false);
    private readonly ManualResetEventSlim _gotStatus = new(false);
    private readonly ManualResetEventSlim _gotMedia = new(false);
    private SslStream? _ssl;
    private int _requestId;
    private volatile bool _running;
    private int _closed;

    // Guarded by _gate
    private string? _transportId;
    private string? _sessionId;
    private string? _launchError;
    private LoadWait? _load;
    private string? _url;
    private long _mediaSession = -1;
    private bool _watching;
    private JsonObject? _status;
    private JsonObject? _mediaStatus;
    private string? _lastShown;
    private int? _volume;
    private bool _muted;

    private sealed class LoadWait(int requestId)
    {
        public readonly int RequestId = requestId;
        public readonly ManualResetEventSlim Done = new(false);
        public string? Problem;
        public bool Format;
        public string? LastState;

        public void Finish(string? problem, bool format = false)
        {
            lock (Done)
            {
                if (Done.IsSet) return;
                Problem = problem;
                Format = format;
                Done.Set();
            }
        }
    }

    /// <summary>
    /// Raised once when the speaker stops playing the stream without <see cref="Stop"/>: the reason, and whether
    /// the speaker itself ended it (stopped there, or another app took it over) rather than dropping out.
    /// </summary>
    public event Action<string, bool>? Closed;

    /// <summary>The speaker's own volume, 0-100 (0 while it's muted), from its last status; null before the first one.</summary>
    public int? Volume { get { lock (_gate) return _volume; } }

    /// <summary>
    /// The speaker's volume changed, whoever changed it: this PC, its own buttons, Google Home, another app or device.
    /// Chromecasts tell everyone who is connected. Raised on the read thread.
    /// </summary>
    public event Action<int>? VolumeChanged;

    /// <summary>The app running on the speaker and what it says it does ("YouTube Music", "Casting: a song"), if any.</summary>
    public (string App, string Text)? Running
    {
        get
        {
            lock (_gate)
                return (_status?["applications"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault() is { } app && Str(app, "isIdleScreen") != "true"
                    ? (Str(app, "displayName") ?? "", Str(app, "statusText") ?? "") : null;
        }
    }

    public void Connect()
    {
        using var cts = new CancellationTokenSource(5000);
        try
        {
            _tcp.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new IOException("the Chromecast didn't answer");
        }
        // Heartbeats flow every 5 s, so 20 s without a word means the speaker is gone. This also bounds the handshake.
        _tcp.ReceiveTimeout = 20_000;
        _tcp.SendTimeout = 10_000;
        // Cast devices present self-signed certificates; trust comes from being on the same network.
        // The check is given once, here: .NET refuses a second one in the SslStream constructor.
        _ssl = new SslStream(_tcp.GetStream(), false);
        _ssl.AuthenticateAsClient(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        });
        _running = true;
        new Thread(ReadLoop) { IsBackground = true, Name = "Cast read" }.Start();
        new Thread(() =>
        {
            while (_running)
            {
                Thread.Sleep(5000);
                if (!_running) break;
                try { Send(NsHeartbeat, Receiver, new JsonObject { ["type"] = "PING" }); } catch { }
            }
        }) { IsBackground = true, Name = "Cast heartbeat" }.Start();
        Send(NsConnection, Receiver, ConnectMessage());
    }

    /// <summary>Asks the speaker what it is doing (volume, the app it runs). Changes nothing and plays nothing.</summary>
    public JsonObject? GetStatus(TimeSpan timeout)
    {
        _gotStatus.Reset();
        Send(NsReceiver, Receiver, new JsonObject { ["type"] = "GET_STATUS", ["requestId"] = NextId() });
        if (!_gotStatus.Wait(timeout)) return null;
        lock (_gate) return _status;
    }

    /// <summary>
    /// Asks the app running on the speaker (by its transport id, from <see cref="GetStatus"/>) what it plays and in
    /// which state. Changes nothing and plays nothing.
    /// </summary>
    public JsonObject? GetMediaStatus(string transportId, TimeSpan timeout)
    {
        _gotMedia.Reset();
        Send(NsConnection, transportId, ConnectMessage());
        Send(NsMedia, transportId, new JsonObject { ["type"] = "GET_STATUS", ["requestId"] = NextId() });
        if (!_gotMedia.Wait(timeout)) return null;
        lock (_gate) return _mediaStatus;
    }

    /// <summary>
    /// Starts the Default Media Receiver if needed and has it play <paramref name="url"/>; returns once the speaker
    /// plays it. Throws <see cref="CastException"/> with the speaker's reason when it can't.
    /// </summary>
    public void Load(string url, string contentType, string title, string? artist, string? imageUrl)
    {
        string tid = Launch();
        Send(NsConnection, tid, ConnectMessage());
        var metadata = new JsonObject { ["metadataType"] = 3, ["title"] = title };   // MusicTrackMediaMetadata
        if (artist != null) metadata["artist"] = artist;
        if (imageUrl != null) metadata["images"] = new JsonArray(new JsonObject { ["url"] = imageUrl });
        var media = new JsonObject
        {
            ["contentId"] = url,
            ["contentType"] = contentType,
            ["streamType"] = "LIVE",
            ["metadata"] = metadata,
        };
        var wait = new LoadWait(NextId());
        lock (_gate)
        {
            _load = wait;
            _url = url;
            _mediaSession = -1;
            _watching = false;
        }
        try
        {
            Send(NsMedia, tid, new JsonObject { ["type"] = "LOAD", ["requestId"] = wait.RequestId, ["media"] = media, ["autoplay"] = true });
            if (!wait.Done.Wait(LoadTimeout))
                wait.Finish(wait.LastState switch
                {
                    null => "the speaker didn't answer the request to play",
                    "BUFFERING" => $"the speaker was still waiting for the audio after {LoadTimeout.TotalSeconds:0} s",
                    var s => $"the speaker's player stayed {s} instead of playing",
                });
        }
        finally
        {
            lock (_gate)
            {
                _load = null;
                _watching = wait.Problem == null;
            }
        }
        if (wait.Problem != null) throw new CastException(wait.Problem, wait.Format);
    }

    public void SetVolume(int percent)
    {
        bool muted;
        lock (_gate) muted = _muted;
        // Turning a muted speaker up does nothing until its mute is off
        if (muted && percent > 0) SetVolume(new JsonObject { ["muted"] = false });
        SetVolume(new JsonObject { ["level"] = Math.Clamp(percent, 0, 100) / 100.0 });
    }

    private void SetVolume(JsonObject volume) =>
        Send(NsReceiver, Receiver, new JsonObject { ["type"] = "SET_VOLUME", ["requestId"] = NextId(), ["volume"] = volume });

    /// <summary>Ends playback on the speaker and disconnects.</summary>
    public void Stop()
    {
        string? sid;
        lock (_gate)
        {
            sid = _sessionId;
            _watching = false;
        }
        _running = false;
        try
        {
            if (sid != null) Send(NsReceiver, Receiver, new JsonObject { ["type"] = "STOP", ["sessionId"] = sid, ["requestId"] = NextId() });
        }
        catch
        {
        }
        Close();
    }

    /// <summary>Disconnects and leaves the speaker as it is.</summary>
    public void Close()
    {
        _running = false;
        try { _tcp.Dispose(); } catch { }
    }

    private int NextId() => Interlocked.Increment(ref _requestId);

    private static JsonObject ConnectMessage() => new() { ["type"] = "CONNECT", ["origin"] = new JsonObject(), ["userAgent"] = "SoundBeam" };

    private string Launch()
    {
        lock (_gate)
        {
            if (_transportId is { } running) return running;
            _launchError = null;
        }
        _launched.Reset();
        Send(NsReceiver, Receiver, new JsonObject { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiver, ["requestId"] = NextId() });
        bool answered = _launched.Wait(TimeSpan.FromSeconds(20));
        lock (_gate)
        {
            if (_transportId is { } t) return t;
            throw new CastException(_launchError ?? (answered || !_running
                ? "the connection to the speaker dropped while its media player started"
                : "the speaker didn't start its media player"));
        }
    }

    private void Raise(string why, bool ended)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        _running = false;
        // Whoever stopped it or took it over may be using that same player session now: Stop must leave it alone.
        if (ended) lock (_gate) _sessionId = null;
        log?.Invoke($"Cast: {(ended ? "ended" : "dropped")}: {why}");
        try { Closed?.Invoke(why, ended); } catch { }
    }

    // ------------------------------------------------------------------------------ wire

    /// <summary>Encodes a CastMessage (protobuf) with a 4-byte big-endian length prefix.</summary>
    public static byte[] Frame(string source, string destination, string ns, string payload)
    {
        var msg = new MemoryStream();
        void Varint(ulong v)
        {
            while ((v & ~0x7FUL) != 0)
            {
                msg.WriteByte((byte)((v & 0x7F) | 0x80));
                v >>= 7;
            }
            msg.WriteByte((byte)v);
        }
        void Field(int n, string s)
        {
            byte[] b = Encoding.UTF8.GetBytes(s);
            Varint((ulong)((n << 3) | 2));
            Varint((ulong)b.Length);
            msg.Write(b);
        }
        Varint(1 << 3); Varint(0);        // protocol_version = CASTV2_1_0
        Field(2, source);
        Field(3, destination);
        Field(4, ns);
        Varint(5 << 3); Varint(0);        // payload_type = STRING
        Field(6, payload);
        byte[] body = msg.ToArray();
        var framed = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(framed, body.Length);
        body.CopyTo(framed, 4);
        return framed;
    }

    private void Send(string ns, string destination, JsonObject payload)
    {
        byte[] f = Frame(Sender, destination, ns, payload.ToJsonString());
        lock (_writeGate)
        {
            SslStream ssl = _ssl ?? throw new IOException("not connected");
            ssl.Write(f);
            ssl.Flush();
        }
    }

    private void ReadLoop()
    {
        string why = "the Chromecast stopped answering";
        try
        {
            var len = new byte[4];
            while (_running)
            {
                _ssl!.ReadExactly(len);
                int n = BinaryPrimitives.ReadInt32BigEndian(len);
                if (n <= 0 || n > 1 << 20) break;
                var buf = new byte[n];
                _ssl.ReadExactly(buf);
                Dictionary<int, string> fields = ParseFields(buf);
                if (!fields.TryGetValue(4, out string? ns) || !fields.TryGetValue(6, out string? payload)) continue;
                JsonObject? json;
                try { json = JsonNode.Parse(payload) as JsonObject; } catch { continue; }
                if (json != null) Handle(ns, fields.GetValueOrDefault(2) ?? "", json);
            }
        }
        catch (Exception e)
        {
            if (_running) log?.Invoke($"Cast: connection: {e.Message}");
        }
        finally
        {
            LoadWait? pending;
            lock (_gate) pending = _load;
            pending?.Finish("the connection to the speaker dropped");
            _launched.Set();
            if (_running) Raise(why, ended: false);
        }
    }

    /// <summary>Logs every message from the speaker except heartbeats (for diagnosing).</summary>
    public bool Verbose { get; set; }

    private void Handle(string ns, string source, JsonObject json)
    {
        string? type = Str(json, "type");
        if (Verbose && type is not ("PING" or "PONG")) log?.Invoke($"Cast: from {source} on {ns[(ns.LastIndexOf('.') + 1)..]}: {Shorten(json.ToJsonString())}");
        switch (type)
        {
            case "PING":
                try { Send(NsHeartbeat, source.Length > 0 ? source : Receiver, new JsonObject { ["type"] = "PONG" }); } catch { }
                return;
            case "PONG":
                return;
            case "RECEIVER_STATUS":
                OnReceiverStatus(json);
                return;
            case "LAUNCH_ERROR":
                lock (_gate) _launchError = "the speaker wouldn't start its media player (" + (Str(json, "reason") ?? "LAUNCH_ERROR") + ")";
                log?.Invoke("Cast: " + json.ToJsonString());
                _launched.Set();
                return;
            case "CLOSE":
                bool ours;
                lock (_gate)
                {
                    ours = source == _transportId;
                    if (ours) _transportId = null;
                }
                if (!ours) return;
                log?.Invoke("Cast: the media player closed the connection");
                OnEnded("the speaker's media player closed", ended: true);
                return;
            case "MEDIA_STATUS" when ns == NsMedia:
                OnMediaStatus(json);
                return;
            case "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST" or "ERROR" when ns == NsMedia:
                log?.Invoke("Cast: " + json.ToJsonString());
                var (text, format) = Explain(json);
                LoadWait? pending;
                lock (_gate) pending = _load;
                if (pending != null)
                {
                    pending.Finish(text, format);
                    return;
                }
                // Later errors arrive with the media status that ends playback (IDLE, ERROR), which reports them.
                return;
            default:
                if (ns == NsMedia || ns == NsReceiver) log?.Invoke("Cast: " + Shorten(json.ToJsonString()));
                return;
        }
    }

    private void OnReceiverStatus(JsonObject json)
    {
        JsonObject? status = json["status"] as JsonObject;
        bool lost = false;
        bool found = false;
        int? volume = null;
        lock (_gate)
        {
            _status = status;
            if (status?["volume"] is JsonObject v && Level(v) is { } level)
            {
                _muted = Str(v, "muted") == "true";
                int now = _muted ? 0 : (int)Math.Round(level * 100);
                if (now != _volume) volume = now;
                _volume = now;
            }
            if (status?["applications"] is JsonArray apps)
            {
                foreach (JsonNode? a in apps)
                {
                    if (a is not JsonObject app || Str(app, "appId") != DefaultMediaReceiver) continue;
                    string? sid = Str(app, "sessionId");
                    if (_watching && sid != _sessionId) continue;   // someone else's session of the same player
                    _transportId = Str(app, "transportId");
                    _sessionId = sid;
                    found = true;
                }
            }
            if (_watching && !found)
            {
                lost = true;
                _watching = false;
            }
        }
        _gotStatus.Set();
        if (volume is { } changed) try { VolumeChanged?.Invoke(changed); } catch { }
        if (found) _launched.Set();
        if (lost) OnEnded("stopped on the speaker, or another app took it over", ended: true);
    }

    private void OnMediaStatus(JsonObject json)
    {
        lock (_gate) _mediaStatus = json;
        _gotMedia.Set();
        if (json["status"] is not JsonArray list) return;
        int requestId = Int(json, "requestId");
        foreach (JsonNode? node in list)
        {
            if (node is not JsonObject s) continue;
            long id = Int(s, "mediaSessionId");
            string? state = Str(s, "playerState");
            string? idle = Str(s, "idleReason");
            string? content = s["media"] is JsonObject m ? Str(m, "contentId") : null;
            LoadWait? pending;
            bool watching;
            lock (_gate)
            {
                pending = _load;
                // The answer to our LOAD names our media session. A status that shows our URL does too, unless it is an
                // ended one: on a reconnect that is the earlier session of this same stream, ending as ours starts.
                if (pending != null && requestId == pending.RequestId) _mediaSession = id;
                else if (_mediaSession < 0 && content != null && content == _url && state != "IDLE") _mediaSession = id;
                if (id != _mediaSession) continue;
                watching = _watching;
            }
            string shown = state + (idle != null ? " (" + idle + ")" : "");
            if (shown != _lastShown)
            {
                _lastShown = shown;
                log?.Invoke("Cast: player " + shown);
            }
            if (pending != null)
            {
                pending.LastState = state;
                if (state == "PLAYING") pending.Finish(null);
                // An error while starting may be the audio format (the error message with its code can come
                // after this status), so let the caller try another format.
                else if (state == "IDLE" && idle != null) pending.Finish(IdleReason(idle, s), format: idle == "ERROR");
                continue;
            }
            if (watching && state == "IDLE" && idle != null)
            {
                lock (_gate) _watching = false;
                bool ended = idle is "CANCELLED" or "INTERRUPTED";
                OnEnded(IdleReason(idle, s), ended);
            }
        }
    }

    private void OnEnded(string why, bool ended)
    {
        LoadWait? pending;
        lock (_gate) pending = _load;
        if (pending != null)
        {
            pending.Finish(why);
            return;
        }
        if (_running) Raise(why, ended);
    }

    private static string IdleReason(string idle, JsonObject status) => idle switch
    {
        "ERROR" => "the speaker couldn't play the audio" + Detail(status),
        "FINISHED" => "the audio stopped reaching the speaker",
        "CANCELLED" => "stopped on the speaker",
        "INTERRUPTED" => "another app took over the speaker",
        _ => "the speaker stopped playing (" + idle + ")",
    };

    private static string Detail(JsonObject j)
    {
        int code = Int(j, "detailedErrorCode");
        return code > 0 ? $" (error {code})" : "";
    }

    /// <summary>
    /// A media error from the speaker in plain words, and whether it is about the audio format (so another format
    /// may work). Codes are the Web Receiver's DetailedErrorCode values.
    /// </summary>
    public static (string Text, bool Format) Explain(JsonObject j)
    {
        string type = Str(j, "type") ?? "ERROR";
        int code = Int(j, "detailedErrorCode");
        string? reason = Str(j, "reason");
        string detail = string.Join(", ", new[] { type, reason, code > 0 ? "error " + code : null }.Where(x => !string.IsNullOrEmpty(x)));
        if (type == "LOAD_CANCELLED") return ($"another app took over the speaker ({detail})", false);
        return code switch
        {
            102 or 104 or 110 => ($"the speaker can't play this kind of audio ({detail})", true),
            103 or (>= 300 and < 400) => ($"the speaker couldn't fetch the audio ({detail})", false),
            904 => ($"another request interrupted it ({detail})", false),
            _ => ($"the speaker couldn't play the audio ({detail})", type is "LOAD_FAILED" or "ERROR"),
        };
    }

    private static string? Str(JsonObject j, string key) =>
        j[key] is JsonValue v ? (v.TryGetValue(out string? s) ? s : v.ToJsonString()) : null;

    private static int Int(JsonObject j, string key) =>
        j[key] is JsonValue v && v.TryGetValue(out double d) ? (int)d : 0;

    private static double? Level(JsonObject volume) =>
        volume["level"] is JsonValue v && v.TryGetValue(out double d) ? Math.Clamp(d, 0, 1) : null;

    private static string Shorten(string s) => s.Length <= 400 ? s : s[..400] + "…";

    /// <summary>Extracts length-delimited string fields from a CastMessage.</summary>
    public static Dictionary<int, string> ParseFields(byte[] b)
    {
        var m = new Dictionary<int, string>();
        int p = 0;
        ulong Varint()
        {
            int shift = 0;
            ulong r = 0;
            while (p < b.Length)
            {
                int x = b[p++];
                r |= (ulong)(x & 0x7F) << shift;
                if ((x & 0x80) == 0) break;
                shift += 7;
            }
            return r;
        }
        while (p < b.Length)
        {
            int key = (int)Varint();
            int field = key >> 3;
            switch (key & 7)
            {
                case 0: Varint(); break;
                case 2:
                    int len = (int)Varint();
                    if (p + len > b.Length) return m;
                    m[field] = Encoding.UTF8.GetString(b, p, len);
                    p += len;
                    break;
                default: return m;
            }
        }
        return m;
    }
}
