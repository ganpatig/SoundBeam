using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers.AirPlay;

/// <summary>
/// The shared AirPlay timeline. Every AirPlay receiver (1 and 2) gets the same RTP packets, sequence
/// numbers and timestamps, anchored to one NTP clock, so they play in sync with each other.
///
/// Each RTP frame stands for one captured frame, so its capture time is known exactly. Sync packets
/// tell a receiver to play the frame captured at t at t + its delay. Packets are held back until
/// <see cref="BufferSeconds"/> before they are due, so a speaker never has to buffer more than that,
/// however long it is delayed to line up with slower speakers.
/// </summary>
public sealed class AirPlayTimeline : IDisposable
{
    public const int Rate = 44100;
    private const int History = 1024;
    private const long NtpEpochOffset = 2208988800L;

    private sealed record Packet(int Seq, uint Rtp, double Time, byte[] Data);

    private readonly NetworkSession _session;
    private readonly Socket _timing = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Socket _control = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly object _gate = new();
    private readonly uint _ssrc = (uint)Random.Shared.Next();
    private readonly byte[]?[] _history = new byte[History][];
    private readonly ConcurrentQueue<Packet> _release = new();
    private readonly AutoResetEvent _queued = new(false);
    private readonly double _baseUnix;
    private readonly double _baseClock;
    private readonly short[] _pending = new short[Alac.FramesPerPacket * 2];
    private int _pendingFrames;
    private double _pendingTime;
    private int _seq = Random.Shared.Next(0xFFFF);
    private uint _rtpPos = (uint)Random.Shared.Next();
    private uint _refRtp;
    private double _refTime = double.NaN;
    private volatile AirPlayOutput[] _sessions = [];
    private volatile bool _running = true;
    private readonly HashSet<string> _timingSeen = new();

    public AirPlayTimeline(NetworkSession session, double bufferSeconds)
    {
        _session = session;
        BufferSeconds = bufferSeconds;
        _timing.Bind(new IPEndPoint(IPAddress.Any, 0));
        _control.Bind(new IPEndPoint(IPAddress.Any, 0));
        _baseUnix = (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;
        _baseClock = session.Now;
        SilentPayload = Alac.EncodeVerbatim(new short[Alac.FramesPerPacket * 2], 0, Alac.FramesPerPacket);
        new Thread(TimingLoop) { IsBackground = true, Name = "AirPlay timing" }.Start();
        new Thread(ControlLoop) { IsBackground = true, Name = "AirPlay control" }.Start();
        new Thread(ReleaseLoop) { IsBackground = true, Name = "AirPlay send" }.Start();
        new Thread(() =>
        {
            while (_running)
            {
                Thread.Sleep(1000);
                foreach (AirPlayOutput s in _sessions) SendSync(s, first: false);
            }
        }) { IsBackground = true, Name = "AirPlay sync" }.Start();
    }

    public int TimingPort => ((IPEndPoint)_timing.LocalEndPoint!).Port;
    public int ControlPort => ((IPEndPoint)_control.LocalEndPoint!).Port;

    /// <summary>How long before it is due a packet is sent: the receivers' buffer.</summary>
    public double BufferSeconds { get; }

    /// <summary>ALAC payload of one packet of silence (sent to muted receivers).</summary>
    internal byte[] SilentPayload { get; }

    /// <summary>Next (sequence number, RTP time) a newly joining receiver will be sent.</summary>
    public (int Seq, uint Rtp) NextPosition()
    {
        lock (_gate)
        {
            return _release.TryPeek(out Packet? p) ? (p.Seq, p.Rtp) : (_seq, _rtpPos);
        }
    }

    public void Activate(AirPlayOutput s)
    {
        lock (_gate)
        {
            SendSync(s, first: true);
            _sessions = [.. _sessions, s];
        }
    }

    public void Deactivate(AirPlayOutput s)
    {
        lock (_gate) _sessions = _sessions.Where(x => x != s).ToArray();
    }

    /// <summary>How long packets are held back: the smallest delay of any receiver, less the buffer.</summary>
    private double Holdback()
    {
        AirPlayOutput[] sessions = _sessions;
        if (sessions.Length == 0) return 0;
        return Math.Max(0, sessions.Min(s => s.DelaySeconds) - BufferSeconds);
    }

    /// <summary>RTP time of the frame captured at <paramref name="time"/>.</summary>
    internal uint RtpAt(double time)
    {
        lock (_gate)
        {
            if (double.IsNaN(_refTime)) return _rtpPos;
            return unchecked(_refRtp + (uint)(long)Math.Round((time - _refTime) * Rate));
        }
    }

    public void Write(PcmBlock block)
    {
        ReadOnlySpan<short> pcm = block.Pcm;
        int off = 0;
        while (off < pcm.Length)
        {
            if (_pendingFrames == 0) _pendingTime = block.Time + (double)(off / 2) / Rate;
            int n = Math.Min(pcm.Length - off, (Alac.FramesPerPacket - _pendingFrames) * 2);
            pcm.Slice(off, n).CopyTo(_pending.AsSpan(_pendingFrames * 2));
            _pendingFrames += n / 2;
            off += n;
            if (_pendingFrames == Alac.FramesPerPacket)
            {
                Emit();
                _pendingFrames = 0;
            }
        }
    }

    private void Emit()
    {
        byte[] payload = Alac.EncodeVerbatim(_pending, 0, Alac.FramesPerPacket);
        lock (_gate)
        {
            int s = _seq;
            var pkt = new byte[12 + payload.Length];
            pkt[0] = 0x80;
            pkt[1] = 0x60;
            BinaryPrimitives.WriteUInt16BigEndian(pkt.AsSpan(2), (ushort)s);
            BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(4), _rtpPos);
            BinaryPrimitives.WriteUInt32BigEndian(pkt.AsSpan(8), _ssrc);
            payload.CopyTo(pkt, 12);
            _history[s & (History - 1)] = pkt;
            _refRtp = _rtpPos;
            _refTime = _pendingTime;
            if (_sessions.Length > 0)
            {
                _release.Enqueue(new Packet(s, _rtpPos, _pendingTime, pkt));
                _queued.Set();
            }
            _seq = (_seq + 1) & 0xFFFF;
            _rtpPos = unchecked(_rtpPos + Alac.FramesPerPacket);
        }
    }

    private void ReleaseLoop()
    {
        while (_running)
        {
            if (!_release.TryPeek(out Packet? p))
            {
                // Nothing to send (no AirPlay speaker, or all sent): sleep until a packet is queued.
                _queued.WaitOne(1000);
                continue;
            }
            double due = p.Time + Holdback();
            double now = _session.Now;
            if (now < due)
            {
                Thread.Sleep((int)Math.Clamp((due - now) * 1000, 1, 5));
                continue;
            }
            _release.TryDequeue(out _);
            foreach (AirPlayOutput s in _sessions) s.SendPacket(p.Seq, p.Data);
        }
    }

    private void SendSync(AirPlayOutput s, bool first)
    {
        IPEndPoint? target = s.ControlTarget();
        if (target == null) return;
        double now = _session.Now;
        uint cur = RtpAt(now - s.DelaySeconds);
        uint next = RtpAt(now - Holdback());
        var p = new byte[20];
        p[0] = first ? (byte)0x90 : (byte)0x80;
        p[1] = 0xD4;
        p[2] = 0x00;
        p[3] = 0x07;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), cur);
        WriteNtp(p.AsSpan(8), UnixAt(now));
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(16), next);
        try { _control.SendTo(p, target); } catch { }
    }

    private double UnixAt(double clock) => _baseUnix + (clock - _baseClock);

    public static void WriteNtp(Span<byte> b, double unixSeconds)
    {
        double whole = Math.Floor(unixSeconds);
        ulong sec = (ulong)whole + NtpEpochOffset;
        ulong frac = (ulong)((unixSeconds - whole) * 4294967296.0);
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)sec);
        BinaryPrimitives.WriteUInt32BigEndian(b[4..], (uint)Math.Min(frac, uint.MaxValue));
    }

    private void TimingLoop()
    {
        var buf = new byte[128];
        while (_running)
        {
            try
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n = _timing.ReceiveFrom(buf, ref from);
                double recv = UnixAt(_session.Now);
                if (_timingSeen.Add(((IPEndPoint)from).Address.ToString()))
                    _session.Log($"AirPlay timing request from {from} ({n} bytes, type 0x{buf[1]:X2})");
                if (n != 32 || buf[0] != 0x80 || buf[1] != 0xD2) continue;
                var res = new byte[32];
                res[0] = 0x80;
                res[1] = 0xD3;
                res[2] = buf[2];
                Array.Copy(buf, 24, res, 8, 8);
                WriteNtp(res.AsSpan(16), recv);
                WriteNtp(res.AsSpan(24), UnixAt(_session.Now));
                _timing.SendTo(res, from);
            }
            catch (SocketException)
            {
                if (!_running) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    private void ControlLoop()
    {
        var buf = new byte[1500];
        while (_running)
        {
            try
            {
                EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                int n = _control.ReceiveFrom(buf, ref from);
                // Retransmit request: 80 d5 <seq> <first seq:2> <count:2>
                if (n < 8 || (buf[1] & 0x7F) != 0x55) continue;
                int first = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(4));
                int count = BinaryPrimitives.ReadUInt16BigEndian(buf.AsSpan(6));
                IPAddress addr = ((IPEndPoint)from).Address;
                AirPlayOutput? session = _sessions.FirstOrDefault(s => Equals(s.RemoteAddress, addr));
                if (session == null) continue;
                for (int i = 0; i < Math.Min(count, History); i++)
                {
                    int s = (first + i) & 0xFFFF;
                    byte[]? old = _history[s & (History - 1)];
                    if (old == null || BinaryPrimitives.ReadUInt16BigEndian(old.AsSpan(2)) != s) continue;
                    session.SendPacket(s, old);
                }
            }
            catch (SocketException)
            {
                if (!_running) break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        _running = false;
        _queued.Set();
        _sessions = [];
        try { _timing.Dispose(); } catch { }
        try { _control.Dispose(); } catch { }
    }
}
