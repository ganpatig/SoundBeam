using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SoundBeam.Speakers.Streaming;

/// <summary>Turns PCM into ADTS AAC frames (one encoder per HTTP client).</summary>
public interface IAacEncoder : IDisposable
{
    /// <summary>Feeds 44.1 kHz interleaved stereo PCM; <paramref name="onFrame"/> receives complete ADTS frames.</summary>
    void Encode(ReadOnlySpan<short> pcm, Action<byte[]> onFrame);
}

/// <summary>
/// Serves the live audio over HTTP:
///  - /stream.wav  endless 44.1 kHz 16-bit PCM WAV (DLNA renderers, VLC)
///  - /stream.aac  ADTS AAC with ICY StreamTitle metadata when asked (Chromecast, Sonos, HEOS)
///  - /artwork.jpg the playing song's cover (Chromecast, DLNA, SoundBeam Receivers show it)
/// All of it behind the session's secret key (<see cref="NetworkSession.Key"/>): /KEY/stream.wav and so on.
/// A client first gets the last few seconds at once, so a speaker starts with its buffer full instead of stopping to
/// fill it (a Chromecast otherwise plays a second and then buffers for twenty). Each client is held back by the delay of the speaker it belongs to, so different systems line up,
/// and gets silence while auto-sync is listening to another speaker.
/// </summary>
public sealed class HttpStreamServer : IDisposable
{
    public const int SampleRate = 44100;
    private const int MetaInt = 8192;

    /// <summary>How much of the sound so far a speaker gets at once when it connects (seconds).</summary>
    public const double HeadStart = 5;

    /// <summary>More than every speaker of a house at once, twice over (some ask for the stream two or three times).</summary>
    private const int MaxConnections = 48;

    /// <summary>How long a whole request may take (ms).</summary>
    internal int RequestWithin = 10_000;

    private int _connections;
    private readonly Queue<PcmBlock> _recent = new();
    private readonly object _recentGate = new();

    private sealed class Client(string host, NetOutput? output)
    {
        public readonly string Host = host;
        public readonly NetOutput? Output = output;
        public readonly BlockingCollection<PcmBlock> Queue = new(4000);   // ~20 s of 5 ms blocks
    }

    private readonly NetworkSession _session;
    private readonly ConcurrentDictionary<Client, byte> _clients = new();
    private readonly ConcurrentDictionary<string, double> _lastRequest = new();
    private TcpListener? _listener;
    private volatile bool _running;

    public HttpStreamServer(NetworkSession session) => _session = session;

    public int Port { get; private set; }

    public bool HasClients => !_clients.IsEmpty;

    /// <summary>When <paramref name="host"/> last asked for anything (session clock), or -∞ if it never did.</summary>
    public double LastRequestFrom(string host) => _lastRequest.TryGetValue(host, out double t) ? t : double.NegativeInfinity;

    public int Start(int preferredPort)
    {
        TcpListener l;
        try
        {
            l = new TcpListener(_session.Options.HttpBind, preferredPort);
            l.Start();
        }
        catch (SocketException)
        {
            l = new TcpListener(_session.Options.HttpBind, 0);
            l.Start();
        }
        _listener = l;
        Port = ((IPEndPoint)l.LocalEndpoint).Port;
        _running = true;
        new Thread(AcceptLoop) { IsBackground = true, Name = "SoundBeam HTTP accept" }.Start();
        return Port;
    }

    private void AcceptLoop()
    {
        while (_running)
        {
            try
            {
                Socket s = _listener!.AcceptSocket();
                if (Interlocked.Increment(ref _connections) > MaxConnections)
                {
                    Interlocked.Decrement(ref _connections);
                    s.Dispose();
                    continue;
                }
                new Thread(() => { try { Handle(s); } finally { Interlocked.Decrement(ref _connections); } })
                    { IsBackground = true, Name = "SoundBeam HTTP client" }.Start();
            }
            catch
            {
                if (!_running) break;
            }
        }
    }

    public void Push(PcmBlock block)
    {
        lock (_recentGate)
        {
            _recent.Enqueue(block);
            while (_recent.TryPeek(out PcmBlock? first) && block.Time - first.Time > HeadStart) _recent.Dequeue();
            foreach (Client c in _clients.Keys)
            {
                try
                {
                    while (!c.Queue.TryAdd(block)) c.Queue.TryTake(out _);   // slow client: drop the oldest, stay live
                }
                catch (InvalidOperationException)
                {
                    // Client is closing.
                }
            }
        }
    }

    private void Handle(Socket sock)
    {
        try
        {
            sock.NoDelay = true;
            sock.ReceiveTimeout = RequestWithin; // a request is sent at once; nothing more is read after it
            long until = Environment.TickCount64 + RequestWithin;
            sock.SendTimeout = 60_000;    // a speaker that stopped taking the sound for this long is gone
            using var stream = new NetworkStream(sock, ownsSocket: true);
            string? requestLine = ReadLine(stream, until);
            if (requestLine == null) return;
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int n = 0; ; n++)
            {
                string? line = ReadLine(stream, until);
                if (string.IsNullOrEmpty(line)) break;
                if (n >= 64) return;
                int i = line.IndexOf(':');
                if (i > 0) headers[line[..i].Trim()] = line[(i + 1)..].Trim();
            }
            string[] parts = requestLine.Split(' ');
            string method = parts.Length > 0 ? parts[0] : "GET";
            string path = parts.Length > 1 ? parts[1].Split('?')[0] : "/";
            string prefix = "/" + _session.Key;
            bool allowed = path.StartsWith(prefix + "/", StringComparison.Ordinal);
            if (allowed) path = path[prefix.Length..];
            IPAddress from = ((IPEndPoint)sock.RemoteEndPoint!).Address;
            string host = (from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from).ToString();
            _lastRequest[host] = _session.Now;
            _session.Log(allowed ? $"HTTP {method} {path} from {host} [{string.Join("; ", headers.Select(h => h.Key + ": " + h.Value))}]"
                : $"HTTP request from {host} refused: it doesn't have this session's key");
            if (!allowed)
            {
                stream.Write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
                return;
            }

            switch (path)
            {
                case "/stream.wav":
                    Stream(stream, method, host, aac: false, icy: false);
                    break;
                case "/stream.aac" when _session.CanEncodeAac:
                    Stream(stream, method, host, aac: true, icy: headers.GetValueOrDefault("icy-metadata") == "1");
                    break;
                case "/artwork.jpg" when _session.ArtworkJpeg is { } art:
                    stream.Write(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: {art.Length}\r\nCache-Control: no-cache\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n"));
                    if (method != "HEAD") stream.Write(art);
                    break;
                default:
                    stream.Write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8);
                    break;
            }
        }
        catch
        {
        }
    }

    /// <summary>One line of a request, at most 8 KB; null at the end. One that trickles in only keeps a connection busy.</summary>
    private static string? ReadLine(Stream s, long until)
    {
        var sb = new StringBuilder();
        while (sb.Length < 8192)
        {
            int c = s.ReadByte();
            if (Environment.TickCount64 > until) throw new IOException("request too slow");
            if (c < 0) return sb.Length == 0 ? null : sb.ToString();
            if (c == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)c);
        }
        return sb.ToString();
    }

    private void Stream(NetworkStream out_, string method, string host, bool aac, bool icy)
    {
        var sb = new StringBuilder();
        sb.Append(icy ? "HTTP/1.0 200 OK\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append($"Content-Type: {(aac ? "audio/aac" : "audio/wav")}\r\n");
        sb.Append("Cache-Control: no-cache\r\n");
        sb.Append("Accept-Ranges: none\r\n");
        // Chromecasts play the stream from a web page (Google's media player); let it read the audio whatever it asks.
        sb.Append("Access-Control-Allow-Origin: *\r\n");
        // Some renderers (LG TVs) refuse a stream without a length; announce a very long one.
        if (!aac && !icy) sb.Append("Content-Length: 4294967295\r\n");
        sb.Append("transferMode.dlna.org: Streaming\r\n");
        sb.Append("contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n");
        if (icy)
        {
            sb.Append("icy-name: SoundBeam\r\n");
            sb.Append($"icy-metaint: {MetaInt}\r\n");
        }
        sb.Append("Connection: close\r\n\r\n");
        out_.Write(Encoding.ASCII.GetBytes(sb.ToString()));
        if (method == "HEAD")
        {
            out_.Flush();
            return;
        }
        if (!aac) out_.Write(WavHeader(SampleRate, 2, 16, 0xFFFFFFFFL));
        out_.Flush();

        var client = new Client(host, _session.OutputForHost(host));
        // The sound so far goes out first, then what comes; no block is missed or sent twice in between. If playing just
        // started, silence makes up the rest of the head start.
        double covered = 0;
        lock (_recentGate)
        {
            if (_recent.TryPeek(out PcmBlock? first) && _recent.LastOrDefault() is { } last)
                covered = last.Time + (double)last.Frames / SampleRate - first.Time;
            foreach (PcmBlock b in _recent) client.Queue.TryAdd(b);
            _clients[client] = 0;
        }
        int pad = (int)(Math.Clamp(HeadStart - covered, 0, HeadStart) * SampleRate);
        IAacEncoder? encoder = aac ? _session.CreateAacEncoder() : null;
        var writer = new IcyWriter(out_, icy ? MetaInt : 0, () => _session.Title);
        short[] silence = [];
        var follow = new StreamDelay();
        void Send(ReadOnlySpan<short> pcm)
        {
            if (encoder != null)
            {
                encoder.Encode(pcm, writer.Write);
                return;
            }
            var bytes = new byte[pcm.Length * 2];
            for (int i = 0; i < pcm.Length; i++) BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), pcm[i]);
            writer.Write(bytes);
        }
        try
        {
            if (pad > 0) Send(new short[pad * 2]);
            while (_running)
            {
                if (!client.Queue.TryTake(out PcmBlock? block, 1000)) continue;
                double delay = client.Output?.DelaySeconds ?? 0;
                // A changed delay: silence goes out now (before the speaker's buffer can run low), or audio is left out.
                int gap = follow.Follow(delay, SampleRate);
                if (gap > 0) Send(new short[gap * 2]);
                int drop = follow.Skip(block.Frames);
                if (drop == block.Frames) continue;
                double wait = block.Time + (double)drop / SampleRate + delay - _session.Now;
                if (wait > 0) Thread.Sleep((int)Math.Min(wait * 1000, 10_000));

                ReadOnlySpan<short> pcm = block.Pcm.AsSpan(drop * 2);
                if (client.Output?.Muted == true)
                {
                    if (silence.Length != pcm.Length) silence = new short[pcm.Length];
                    pcm = silence;
                }
                Send(pcm);
            }
        }
        catch
        {
            // Client went away.
        }
        finally
        {
            _clients.TryRemove(client, out _);
            encoder?.Dispose();
            _session.Log($"HTTP client {host} disconnected");
        }
    }

    /// <summary>Writes the stream, inserting a Shoutcast metadata block every <c>metaInt</c> bytes when asked to.</summary>
    private sealed class IcyWriter(Stream out_, int interval, Func<string> title)
    {
        private readonly int _interval = interval;
        private int _untilMeta = interval;
        private string? _lastTitle;

        public void Write(byte[] data)
        {
            if (_interval <= 0)
            {
                out_.Write(data);
                return;
            }
            int off = 0;
            while (off < data.Length)
            {
                int n = Math.Min(_untilMeta, data.Length - off);
                out_.Write(data, off, n);
                off += n;
                _untilMeta -= n;
                if (_untilMeta == 0)
                {
                    out_.Write(MetaBlock(title(), ref _lastTitle));
                    _untilMeta = _interval;
                }
            }
        }
    }

    /// <summary>A Shoutcast metadata block: length/16 byte, then "StreamTitle='...';" padded; a single 0 when unchanged.</summary>
    public static byte[] MetaBlock(string title, ref string? lastTitle)
    {
        if (title == lastTitle) return [0];
        lastTitle = title;
        byte[] text = Encoding.UTF8.GetBytes($"StreamTitle='{title.Replace("'", "’")}';");
        int blocks = Math.Min(255, (text.Length + 15) / 16);
        var block = new byte[1 + blocks * 16];
        block[0] = (byte)blocks;
        Array.Copy(text, 0, block, 1, Math.Min(text.Length, blocks * 16));
        return block;
    }

    /// <summary>A 44-byte canonical PCM WAV header; 0xFFFFFFFF as length for live streams.</summary>
    public static byte[] WavHeader(int sampleRate, int channels, int bits, long dataLen)
    {
        var b = new byte[44];
        uint len = (uint)Math.Min(dataLen, 0xFFFFFFFFL);
        "RIFF"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)Math.Min(36 + dataLen, 0xFFFFFFFFL));
        "WAVE"u8.CopyTo(b.AsSpan(8));
        "fmt "u8.CopyTo(b.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(22), (short)channels);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), sampleRate * channels * bits / 8);
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(32), (short)(channels * bits / 8));
        BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(34), (short)bits);
        "data"u8.CopyTo(b.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40), len);
        return b;
    }

    /// <summary>A 7-byte ADTS header (MPEG-4 AAC LC, no CRC) for a frame of <paramref name="frameLen"/> bytes including the header.</summary>
    public static void WriteAdtsHeader(Span<byte> h, int frameLen, int sampleRate, int channels)
    {
        const int profile = 2;   // AAC LC
        int freqIdx = sampleRate switch
        {
            96000 => 0, 88200 => 1, 64000 => 2, 48000 => 3, 44100 => 4, 32000 => 5,
            24000 => 6, 22050 => 7, 16000 => 8, 12000 => 9, 11025 => 10, 8000 => 11, _ => 4,
        };
        h[0] = 0xFF;
        h[1] = 0xF1;
        h[2] = (byte)(((profile - 1) << 6) | (freqIdx << 2) | (channels >> 2));
        h[3] = (byte)(((channels & 3) << 6) | (frameLen >> 11));
        h[4] = (byte)((frameLen & 0x7FF) >> 3);
        h[5] = (byte)(((frameLen & 7) << 5) | 0x1F);
        h[6] = 0xFC;
    }

    public void Dispose()
    {
        _running = false;
        try { _listener?.Stop(); } catch { }
        foreach (Client c in _clients.Keys) c.Queue.CompleteAdding();
        _clients.Clear();
    }
}
