using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SoundBeam.Speakers.AirPlay;

public sealed class RtspResponse(int status, string reason, Dictionary<string, string> headers, byte[] body)
{
    public int Status { get; } = status;
    public string Reason { get; } = reason;
    public byte[] Body { get; } = body;
    public bool Ok => Status is >= 200 and <= 299;
    public string? Header(string name) => headers.TryGetValue(name.ToLowerInvariant(), out string? v) ? v : null;
}

/// <summary>
/// RTSP/HTTP-style request/response connection used by AirPlay. After pairing,
/// <see cref="EnableEncryption"/> switches the stream to HomeKit framing: [len:2 LE][ciphertext][tag:16],
/// ChaCha20-Poly1305, nonce = 64-bit LE frame counter, AAD = the 2-byte length.
/// </summary>
public sealed class RtspConnection : IDisposable
{
    private readonly TcpClient _tcp = new();
    private Stream _stream = Stream.Null;
    private readonly object _gate = new();
    private int _cseq = 1;

    private ChaChaKey? _writeKey, _readKey;
    private long _writeCounter, _readCounter;
    private byte[] _plainBuf = [];
    private int _plainPos;
    /// <summary>Speakers' answers are a few KB; more would only use up memory.</summary>
    private const int MaxBody = 1 << 20;
    private const int MaxLine = 1 << 14;
    private readonly byte[] _readBuf = new byte[16384];
    private int _readLen, _readPos;

    public RtspConnection(string host, int port)
    {
        Host = host;
        Port = port;
    }

    public string Host { get; }
    public int Port { get; }

    /// <summary>Our own address on the connection, as the receiver sees it.</summary>
    public string LocalAddress => (_tcp.Client.LocalEndPoint as IPEndPoint)?.Address.ToString() ?? "0.0.0.0";

    public IPAddress? RemoteAddress => (_tcp.Client.RemoteEndPoint as IPEndPoint)?.Address;

    /// <summary>Headers added to every request.</summary>
    public Dictionary<string, string> CommonHeaders { get; } = new();

    public void Connect(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            _tcp.ConnectAsync(Host, Port, cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new IOException($"no reply from {Host}:{Port}");
        }
        _tcp.NoDelay = true;
        _tcp.ReceiveTimeout = 10_000;
        _tcp.SendTimeout = 10_000;
        _tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        _stream = _tcp.GetStream();
    }

    /// <summary>How long the speaker may take over the next answers.</summary>
    public void AnswerWithin(int ms) => _tcp.ReceiveTimeout = _tcp.SendTimeout = ms;

    public void EnableEncryption(byte[] sharedSecret)
    {
        lock (_gate)
        {
            _writeKey = new ChaChaKey(Crypto.HkdfSha512(sharedSecret, "Control-Salt", "Control-Write-Encryption-Key"));
            _readKey = new ChaChaKey(Crypto.HkdfSha512(sharedSecret, "Control-Salt", "Control-Read-Encryption-Key"));
        }
    }

    public RtspResponse Request(string method, string uri, byte[]? body = null, string? contentType = null,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        lock (_gate)
        {
            var sb = new StringBuilder();
            sb.Append($"{method} {uri} RTSP/1.0\r\n");
            sb.Append($"CSeq: {_cseq++}\r\n");
            foreach (var (k, v) in CommonHeaders) sb.Append($"{k}: {v}\r\n");
            if (headers != null) foreach (var (k, v) in headers) sb.Append($"{k}: {v}\r\n");
            if (contentType != null) sb.Append($"Content-Type: {contentType}\r\n");
            sb.Append($"Content-Length: {body?.Length ?? 0}\r\n\r\n");
            byte[] head = Encoding.Latin1.GetBytes(sb.ToString());
            Send(body != null ? [.. head, .. body] : head);
            return ReadResponse();
        }
    }

    private void Send(byte[] data)
    {
        ChaChaKey? key = _writeKey;
        if (key == null)
        {
            _stream.Write(data);
        }
        else
        {
            // Frames of up to 1024 bytes: 2-byte length, ciphertext, 16-byte tag; all sent in one write.
            int count = (data.Length + 1023) / 1024;
            var frames = new byte[data.Length + count * 18];
            int off = 0, at = 0;
            while (off < data.Length)
            {
                int n = Math.Min(1024, data.Length - off);
                frames[at] = (byte)(n & 0xFF);
                frames[at + 1] = (byte)(n >> 8);
                key.Seal(Crypto.CounterNonce(_writeCounter++), data.AsSpan(off, n), frames.AsSpan(at + 2, n + 16), frames.AsSpan(at, 2));
                off += n;
                at += n + 18;
            }
            _stream.Write(frames);
        }
        _stream.Flush();
    }

    // --- reading ----------------------------------------------------------------------------

    private int RawByte()
    {
        if (_readPos >= _readLen)
        {
            _readLen = _stream.Read(_readBuf, 0, _readBuf.Length);
            _readPos = 0;
            if (_readLen <= 0)
            {
                _readLen = 0;
                return -1;
            }
        }
        return _readBuf[_readPos++];
    }

    private void RawExactly(Span<byte> dst)
    {
        for (int i = 0; i < dst.Length; i++)
        {
            int b = RawByte();
            if (b < 0) throw new IOException("Unexpected end of stream");
            dst[i] = (byte)b;
        }
    }

    private int ReadByte()
    {
        if (_readKey == null) return RawByte();
        if (_plainPos >= _plainBuf.Length && !ReadFrame()) return -1;
        return _plainBuf[_plainPos++];
    }

    private bool ReadFrame()
    {
        ChaChaKey key = _readKey!;
        int l0 = RawByte(), l1 = RawByte();
        if (l0 < 0 || l1 < 0) return false;
        int n = l0 | (l1 << 8);
        var sealed_ = new byte[n + 16];
        RawExactly(sealed_);
        _plainBuf = key.Open(Crypto.CounterNonce(_readCounter++), sealed_, [(byte)l0, (byte)l1]);
        _plainPos = 0;
        return true;
    }

    private string? ReadLine()
    {
        var sb = new StringBuilder();
        while (true)
        {
            int c = ReadByte();
            if (c < 0) return sb.Length == 0 ? null : sb.ToString();
            if (c == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)c);
            if (sb.Length > MaxLine) throw new IOException($"An answer from {Host} that's not an AirPlay speaker's");
        }
    }

    private RtspResponse ReadResponse()
    {
        string statusLine = ReadLine() ?? throw new IOException($"Connection closed by {Host}");
        while (statusLine.Trim().Length == 0) statusLine = ReadLine() ?? throw new IOException($"Connection closed by {Host}");
        string[] parts = statusLine.Split(' ', 3);
        if (parts.Length < 2 || !int.TryParse(parts[1], out int status)) throw new IOException("Bad response: " + statusLine);
        var headers = new Dictionary<string, string>();
        while (true)
        {
            string? line = ReadLine();
            if (string.IsNullOrEmpty(line)) break;
            int idx = line.IndexOf(':');
            if (headers.Count > 100) throw new IOException($"An answer from {Host} that's not an AirPlay speaker's");
            if (idx > 0) headers[line[..idx].Trim().ToLowerInvariant()] = line[(idx + 1)..].Trim();
        }
        int len = headers.TryGetValue("content-length", out string? cl) && int.TryParse(cl, out int l) ? l : 0;
        if (len is < 0 or > MaxBody) throw new IOException($"An answer of {len} bytes from {Host} is not an AirPlay speaker's");
        var body = new byte[len];
        for (int i = 0; i < len; i++)
        {
            int b = ReadByte();
            if (b < 0) throw new IOException("Truncated body from " + Host);
            body[i] = (byte)b;
        }
        return new RtspResponse(status, parts.Length > 2 ? parts[2] : "", headers, body);
    }

    public void Dispose()
    {
        try { _tcp.Dispose(); } catch { }
        _writeKey?.Dispose();
        _readKey?.Dispose();
    }
}
