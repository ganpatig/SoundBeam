using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SoundBeam.Speakers.Streaming;

/// <summary>
/// Google Cast v2 sender: TLS to port 8009, length-prefixed CastMessage protobufs carrying JSON.
/// Launches the Default Media Receiver and loads the live stream URL.
/// </summary>
public sealed class CastClient(string host, int port)
{
    public const string DefaultMediaReceiver = "CC1AD845";
    private const string Sender = "sender-soundbeam";
    private const string Receiver = "receiver-0";
    private const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    private const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    private const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string NsMedia = "urn:x-cast:com.google.cast.media";

    private readonly TcpClient _tcp = new();
    private readonly object _writeGate = new();
    private SslStream? _ssl;
    private int _requestId = 1;
    private volatile bool _running;
    private volatile string? _transportId;
    private volatile string? _sessionId;
    private ManualResetEventSlim _launched = new(false);

    public event Action? Closed;

    public void Connect()
    {
        using var cts = new CancellationTokenSource(5000);
        try
        {
            _tcp.ConnectAsync(host, port, cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new IOException("Chromecast did not answer");
        }
        // Cast devices present self-signed certificates; trust comes from being on the same network.
        _ssl = new SslStream(_tcp.GetStream(), false, (_, _, _, _) => true);
        _ssl.AuthenticateAsClient(new SslClientAuthenticationOptions { TargetHost = host, RemoteCertificateValidationCallback = (_, _, _, _) => true });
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
        Send(NsConnection, Receiver, new JsonObject { ["type"] = "CONNECT" });
    }

    public void Load(string url, string contentType, string title, string? artist, string? imageUrl)
    {
        if (_transportId == null)
        {
            _launched = new ManualResetEventSlim(false);
            Send(NsReceiver, Receiver, new JsonObject { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiver, ["requestId"] = Interlocked.Increment(ref _requestId) });
            if (!_launched.Wait(TimeSpan.FromSeconds(20))) throw new IOException("Chromecast did not start the media receiver");
        }
        string tid = _transportId ?? throw new IOException("No Cast transport");
        Send(NsConnection, tid, new JsonObject { ["type"] = "CONNECT" });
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
        Send(NsMedia, tid, new JsonObject { ["type"] = "LOAD", ["requestId"] = Interlocked.Increment(ref _requestId), ["media"] = media, ["autoplay"] = true });
    }

    public void SetVolume(int percent) =>
        Send(NsReceiver, Receiver, new JsonObject
        {
            ["type"] = "SET_VOLUME",
            ["requestId"] = Interlocked.Increment(ref _requestId),
            ["volume"] = new JsonObject { ["level"] = Math.Clamp(percent, 0, 100) / 100.0 },
        });

    public void Stop()
    {
        _running = false;
        try
        {
            if (_sessionId is { } sid)
                Send(NsReceiver, Receiver, new JsonObject { ["type"] = "STOP", ["sessionId"] = sid, ["requestId"] = Interlocked.Increment(ref _requestId) });
        }
        catch
        {
        }
        try { _tcp.Dispose(); } catch { }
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
            _ssl!.Write(f);
            _ssl.Flush();
        }
    }

    private void ReadLoop()
    {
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
        catch
        {
        }
        finally
        {
            if (_running)
            {
                _running = false;
                Closed?.Invoke();
            }
        }
    }

    private void Handle(string ns, string source, JsonObject json)
    {
        switch (json["type"]?.GetValue<string>())
        {
            case "PING":
                try { Send(NsHeartbeat, source.Length > 0 ? source : Receiver, new JsonObject { ["type"] = "PONG" }); } catch { }
                break;
            case "RECEIVER_STATUS":
                if (json["status"]?["applications"] is not JsonArray apps) return;
                foreach (JsonNode? a in apps)
                {
                    if (a?["appId"]?.GetValue<string>() != DefaultMediaReceiver) continue;
                    _transportId = a["transportId"]?.GetValue<string>();
                    _sessionId = a["sessionId"]?.GetValue<string>();
                    _launched.Set();
                }
                break;
            case "CLOSE":
                if (source == _transportId) _transportId = null;
                break;
            case "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST" when ns == NsMedia:
                _running = false;
                Closed?.Invoke();
                break;
        }
    }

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
