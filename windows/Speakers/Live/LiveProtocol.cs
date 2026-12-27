using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using SoundBeam.Speakers.Discovery;

namespace SoundBeam.Speakers.Live;

/// <summary>
/// "SoundBeam Live": a deliberately minimal low-latency protocol, shared with the SoundBeam Android
/// app and the SoundBeam Receiver for Fire TV.
///
/// Raw 16-bit PCM in small UDP packets (up to 256 frames, about 5 ms), no codec, no TCP, no retransmission.
/// The receiver keeps only what the network needs in reserve.
///
/// Packet: "SBL1" | type:u8 | channels:u8 | frames:u16 | seq:u32 | sampleRate:u32 | payload (big-endian header)
///   type 0 = audio (payload = interleaved s16le), 1 = info (UTF-8 sender name), 2 = stop,
///   3 = metadata (UTF-8 JSON: title, artist, album, artworkUrl, isPlaying), 4 = due (ms as UTF-8 digits: how long after
///   the sound being sent now its picture shows; since 1.0.1). Unknown types are ignored.
/// Discovery: the sender broadcasts "SBL1?" to UDP <see cref="DiscoveryPort"/>; receivers answer with JSON
///   {"name": "...", "port": 12890, "kind": "phone" | "receiver"}.
/// </summary>
public static class LiveProtocol
{
    public const int AudioPort = 12890;
    public const int DiscoveryPort = 12891;
    public const int FramesPerPacket = 256;
    public const int Header = 16;
    public const int TypeAudio = 0;
    public const int TypeInfo = 1;
    public const int TypeStop = 2;
    public const int TypeMeta = 3;
    public const int TypeDue = 4;

    private static readonly byte[] Magic = "SBL1"u8.ToArray();
    public static readonly byte[] Probe = "SBL1?"u8.ToArray();

    public sealed record Packet(int Type, long Seq, int SampleRate, int Channels, short[] Pcm, string? Text);

    public static byte[] Encode(int type, long seq, int sampleRate, int channels, ReadOnlySpan<short> pcm, int frames,
        float gain = 1f, string? text = null)
    {
        byte[]? textBytes = text != null ? Encoding.UTF8.GetBytes(text) : null;
        int payload = type == TypeAudio ? frames * channels * 2 : textBytes?.Length ?? 0;
        var b = new byte[Header + payload];
        Magic.CopyTo(b, 0);
        b[4] = (byte)type;
        b[5] = (byte)channels;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(6), (ushort)frames);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), (uint)seq);
        BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(12), sampleRate);
        if (type == TypeAudio)
        {
            for (int i = 0; i < frames * channels; i++)
            {
                short s = pcm[i];
                if (gain != 1f) s = (short)Math.Clamp((int)(s * gain), short.MinValue, short.MaxValue);
                BinaryPrimitives.WriteInt16LittleEndian(b.AsSpan(Header + i * 2), s);
            }
        }
        else if (textBytes != null)
        {
            textBytes.CopyTo(b, Header);
        }
        return b;
    }

    public static Packet? Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < Header || !data[..4].SequenceEqual(Magic)) return null;
        int type = data[4];
        int channels = Math.Clamp((int)data[5], 1, 2);
        int frames = BinaryPrimitives.ReadUInt16BigEndian(data[6..]);
        long seq = BinaryPrimitives.ReadUInt32BigEndian(data[8..]);
        int rate = BinaryPrimitives.ReadInt32BigEndian(data[12..]);
        switch (type)
        {
            case TypeAudio:
            {
                int n = Math.Min(frames * channels, (data.Length - Header) / 2);
                if (rate is < 8_000 or > 192_000 || n == 0) return null; // nothing could play it
                var pcm = new short[n];
                for (int i = 0; i < n; i++) pcm[i] = BinaryPrimitives.ReadInt16LittleEndian(data[(Header + i * 2)..]);
                return new Packet(type, seq, rate, channels, pcm, null);
            }
            case TypeInfo:
            case TypeMeta:
            case TypeDue:
                return new Packet(type, seq, rate, channels, [], Encoding.UTF8.GetString(data[Header..]));
            default:
                return new Packet(type, seq, rate, channels, [], null);
        }
    }

    public sealed record Found(string Name, string Host, int Port, string Kind);

    /// <summary>Finds phones that listen (Watch together) and SoundBeam Receivers on the same network.</summary>
    public static List<Found> Discover(TimeSpan timeout, CancellationToken cancel = default)
    {
        var found = new Dictionary<string, Found>();
        var senders = LocalNetwork.OpenSockets(broadcast: true);
        try
        {
            for (int round = 0; round < 2; round++)
            {
                foreach (var (iface, s) in senders)
                {
                    foreach (IPAddress target in new[] { iface.Broadcast, IPAddress.Broadcast })
                    {
                        try { s.SendTo(Probe, new IPEndPoint(target, DiscoveryPort)); } catch { }
                    }
                }
            }
            LocalNetwork.Receive(senders.Select(s => s.Socket).ToList(), timeout, (d, from) =>
            {
                try
                {
                    if (JsonNode.Parse(d) is not JsonObject j) return;
                    string host = from.Address.ToString();
                    string name = j["name"]?.GetValue<string>() ?? "Phone";
                    int port = j["port"] is JsonValue p && p.TryGetValue(out int v) ? v : AudioPort;
                    string kind = j["kind"]?.GetValue<string>() ?? "phone";
                    lock (found) found[host] = new Found(name, host, port, kind);
                }
                catch
                {
                }
            }, cancel);
        }
        finally
        {
            foreach (var (_, s) in senders) s.Dispose();
        }
        return found.Values.ToList();
    }
}

/// <summary>Sends live PCM to one listener, in packets of at most 256 frames.</summary>
public sealed class LiveSender : IDisposable
{
    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly IPEndPoint _target;
    private readonly string _senderName;
    private readonly int _channels;
    private int _sampleRate;
    private long _seq;

    public LiveSender(string host, int port, string senderName, int sampleRate, int channels)
    {
        _target = new IPEndPoint(IPAddress.Parse(host), port);
        _senderName = senderName;
        _sampleRate = sampleRate;
        _channels = channels;
    }

    private IDisposable? _priority;

    /// <summary>Its packets go ahead of downloads. May take a moment the first time (Windows starts a service for it).</summary>
    public void GoFirst()
    {
        try { _priority ??= WifiPriority.Of(_socket, _target); } catch (ObjectDisposedException) { }
    }

    public float Gain { get; set; } = 1f;

    /// <summary>All of it goes out now, in as few packets as it takes and about equally long ones: nothing waits for the next block.</summary>
    public void Send(ReadOnlySpan<short> pcm, int sampleRate = 0)
    {
        if (sampleRate > 0) _sampleRate = sampleRate;
        int frames = pcm.Length / _channels, parts = (frames + LiveProtocol.FramesPerPacket - 1) / LiveProtocol.FramesPerPacket;
        for (int i = 0, from = 0; i < parts; i++)
        {
            int to = (int)((long)frames * (i + 1) / parts);
            SendRaw(LiveProtocol.Encode(LiveProtocol.TypeAudio, _seq++, _sampleRate, _channels, pcm[(from * _channels)..(to * _channels)], to - from, Gain));
            from = to;
        }
    }

    public void SendInfo() => SendRaw(LiveProtocol.Encode(LiveProtocol.TypeInfo, _seq, _sampleRate, _channels, default, 0, text: _senderName));

    public void SendMeta(string json) => SendRaw(LiveProtocol.Encode(LiveProtocol.TypeMeta, _seq, _sampleRate, _channels, default, 0, text: json));

    /// <summary>The picture of the sound being sent now shows in <paramref name="ms"/>.</summary>
    public void SendDue(int ms) => SendRaw(LiveProtocol.Encode(LiveProtocol.TypeDue, _seq, _sampleRate, _channels, default, 0, text: ms.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    public void SendStop()
    {
        byte[] p = LiveProtocol.Encode(LiveProtocol.TypeStop, _seq, _sampleRate, _channels, default, 0);
        for (int i = 0; i < 3; i++) SendRaw(p);
    }

    private void SendRaw(byte[] p)
    {
        try { _socket.SendTo(p, _target); } catch { }
    }

    public void Dispose()
    {
        _priority?.Dispose();
        _socket.Dispose();
    }
}

/// <summary>Has the Wi-Fi send a socket's packets ahead of downloads, the way it treats a film (Windows' qWAVE; needs no rights).</summary>
internal sealed class WifiPriority : IDisposable
{
    IntPtr _qos;

    public static IDisposable? Of(Socket s, IPEndPoint to)
    {
        var p = new WifiPriority();
        try
        {
            var version = new Version { Major = 1 };
            if (!QOSCreateHandle(ref version, out p._qos)) return null;
            byte[] address = new byte[16]; // sockaddr_in
            address[0] = 2;
            BinaryPrimitives.WriteUInt16BigEndian(address.AsSpan(2), (ushort)to.Port);
            to.Address.TryWriteBytes(address.AsSpan(4), out _);
            uint flow = 0;
            if (QOSAddSocketToFlow(p._qos, s.Handle, address, 3 /*audio and video*/, 2 /*no test traffic*/, ref flow)) return p;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { } // some editions of Windows come without
        p.Dispose();
        return null;
    }

    public void Dispose()
    {
        IntPtr h = Interlocked.Exchange(ref _qos, IntPtr.Zero);
        if (h != IntPtr.Zero) QOSCloseHandle(h);
    }

    struct Version { public ushort Major, Minor; }

    [DllImport("qwave.dll", SetLastError = true)] static extern bool QOSCreateHandle(ref Version version, out IntPtr handle);
    [DllImport("qwave.dll", SetLastError = true)] static extern bool QOSAddSocketToFlow(IntPtr handle, IntPtr socket, byte[] to, int traffic, uint flags, ref uint flow);
    [DllImport("qwave.dll", SetLastError = true)] static extern bool QOSCloseHandle(IntPtr handle);
}
