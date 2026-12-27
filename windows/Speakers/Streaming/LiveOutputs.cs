using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Live;

namespace SoundBeam.Speakers.Streaming;

/// <summary>
/// Streams with the low-latency SoundBeam Live protocol: to a phone in SoundBeam's "Listen to a
/// friend" mode, or to a SoundBeam Receiver on a Fire TV / Android TV.
/// <para>A phone gets the sound the moment Windows has it, and hears how long the picture waits for this PC's own sound,
/// so it can be in step with the film.</para>
/// </summary>
public sealed class LiveOutput(NetDevice device) : NetOutput(device)
{
    private readonly BlockingCollection<PcmBlock> _queue = new(4000);
    private LiveSender? _sender;

    protected internal override bool InAHurry => Device.Protocol == NetProtocol.Live;

    protected override void Start()
    {
        var s = new LiveSender(Device.Host, Device.Port, Session.Options.SenderName, HttpStreamServer.SampleRate, 2) { Gain = Volume / 100f };
        s.SendInfo();
        _sender = s;
        new Thread(() =>
        {
            if (InAHurry) _sender?.GoFirst();
            for (int i = 0; !Stopping; i++)
            {
                if (InAHurry && Session.Options.PictureDue() is { } ms) _sender?.SendDue(ms);
                Thread.Sleep(i < 4 ? 250 : 1000); // it isn't known at once
                _sender?.SendInfo();
            }
        }) { IsBackground = true, Name = "Live info" }.Start();
        new Thread(SendLoop) { IsBackground = true, Name = "Live send" }.Start();
        if (Session.Song == null && Device.Protocol == NetProtocol.Receiver)
            s.SendMeta(new JsonObject { ["title"] = Session.Title, ["artist"] = "", ["album"] = "", ["artworkUrl"] = "", ["isPlaying"] = true }.ToJsonString());
    }

    /// <summary>A SoundBeam Receiver (TV) shows the song; a friend's phone has no screen for it.</summary>
    protected internal override void OnSong(NowPlaying song)
    {
        if (Device.Protocol != NetProtocol.Receiver || _sender is not { } s) return;
        s.SendMeta(new JsonObject
        {
            ["title"] = song.Title ?? "", ["artist"] = song.Artist ?? "", ["album"] = song.Album ?? "",
            ["artworkUrl"] = Session.ArtworkUrlFor(Device.Host) ?? "", ["isPlaying"] = song.Playing,
        }.ToJsonString());
    }

    protected internal override void OnBlock(PcmBlock block)
    {
        if (_sender != null && !InAHurry) Offer(_queue, block);
    }

    private volatile bool _waits;

    protected internal override void OnAtOnce(PcmBlock block)
    {
        if (_sender is not { } s) return;
        if (DelaySeconds > 0) _waits = true; // from then on in order, by way of the queue
        if (_waits) Offer(_queue, block);
        else s.Send(Muted ? new short[block.Pcm.Length] : block.Pcm, block.Rate);
    }

    private void SendLoop()
    {
        short[] silence = [];
        var follow = new StreamDelay();
        while (!Stopping)
        {
            if (!_queue.TryTake(out PcmBlock? b, 200)) continue;
            // A changed delay: silence goes out now, or audio is left out (see StreamDelay).
            int gap = follow.Follow(DelaySeconds, b.Rate);
            if (gap > 0) _sender?.Send(new short[gap * 2], b.Rate);
            int drop = follow.Skip(b.Frames);
            if (drop == b.Frames) continue;
            WaitUntil(b.Time + (double)drop / b.Rate + DelaySeconds);
            ReadOnlySpan<short> pcm = b.Pcm.AsSpan(drop * 2);
            if (Muted)
            {
                if (silence.Length != pcm.Length) silence = new short[pcm.Length];
                pcm = silence;
            }
            _sender?.Send(pcm, b.Rate);
        }
    }

    protected override void ApplyVolume(int percent)
    {
        if (_sender != null) _sender.Gain = percent / 100f;
    }

    protected override void Stop()
    {
        LiveSender? s = _sender;
        _sender = null;
        if (s == null) return;
        s.SendStop();
        s.Dispose();
    }
}

/// <summary>
/// AriaCast sender (Music Assistant's AriaCast receiver, AriaCast servers, and the SoundBeam Receiver
/// without Live). Audio is 48 kHz stereo PCM in 3840-byte (20 ms) WebSocket binary frames; volume and
/// metadata go over side channels.
/// </summary>
public sealed class AriaCastOutput(NetDevice device) : NetOutput(device)
{
    public const int OutRate = 48000;
    public const int FrameBytes = 3840;

    private readonly BlockingCollection<(double Time, byte[] Data)> _queue = new(400);
    private readonly LinearResampler _resampler = new(HttpStreamServer.SampleRate, OutRate);
    private readonly byte[] _frame = new byte[FrameBytes];
    private int _framePos;
    private double _frameTime;
    private ClientWebSocket? _audio, _control, _meta;
    private volatile bool _active;

    private string Base => $"ws://{Device.Host}:{Device.Port}";
    private bool IsMusicPlatform => Device.TxtValue("platform")?.Contains("Music", StringComparison.OrdinalIgnoreCase) == true;

    protected override void Start()
    {
        var ready = new ManualResetEventSlim(false);
        ClientWebSocket a = Open("/audio", 5) ?? throw new IOException($"Could not connect to {Device.Host}:{Device.Port}");
        _audio = a;
        new Thread(() => ReceiveText(a, text =>
        {
            try
            {
                var j = JsonNode.Parse(text) as JsonObject;
                if (j?["status"]?.GetValue<string>() == "READY" || j?["type"]?.GetValue<string>() == "handshake") ready.Set();
            }
            catch
            {
            }
        }, () =>
        {
            if (!Stopping) SetState(OutputState.Failed, "receiver closed the connection");
            _active = false;
        })) { IsBackground = true, Name = "AriaCast audio" }.Start();
        if (!ready.Wait(3000)) throw new IOException("Receiver did not send READY (it may already be busy)");
        _active = true;
        new Thread(SendLoop) { IsBackground = true, Name = "AriaCast send" }.Start();

        // Optional side channels: failures here don't stop audio.
        _control = Open("/control", 3);
        _meta = Open("/metadata", 3);
        if (_meta != null)
        {
            if (Session.Song == null)
            {
                var data = new JsonObject { ["title"] = Session.Title, ["artist"] = null, ["album"] = null, ["artworkUrl"] = null, ["isPlaying"] = true };
                lock (_meta) SendText(_meta, new JsonObject { ["type"] = "update", ["data"] = data }.ToJsonString());
            }
        }
    }

    protected internal override void OnSong(NowPlaying song)
    {
        if (_meta is not { State: WebSocketState.Open } m) return;
        var data = new JsonObject
        {
            ["title"] = song.Title, ["artist"] = song.Artist, ["album"] = song.Album,
            ["artworkUrl"] = Session.ArtworkUrlFor(Device.Host),
            ["durationMs"] = (long)(song.DurationSeconds * 1000),
            ["positionMs"] = (long)(song.PositionAtTime(Session.Now) * 1000),
            ["isPlaying"] = song.Playing,
        };
        try { lock (m) SendText(m, new JsonObject { ["type"] = "update", ["data"] = data }.ToJsonString()); } catch { }
    }

    private ClientWebSocket? Open(string path, int seconds)
    {
        var ws = new ClientWebSocket();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            ws.ConnectAsync(new Uri(Base + path), cts.Token).GetAwaiter().GetResult();
            return ws;
        }
        catch
        {
            ws.Dispose();
            return null;
        }
    }

    private static void ReceiveText(ClientWebSocket ws, Action<string> onText, Action onClosed)
    {
        var buf = new byte[8192];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var sb = new StringBuilder();
                WebSocketReceiveResult r;
                do
                {
                    r = ws.ReceiveAsync(buf, CancellationToken.None).GetAwaiter().GetResult();
                    if (r.MessageType == WebSocketMessageType.Close) throw new IOException("closed");
                    if (r.MessageType == WebSocketMessageType.Text) sb.Append(Encoding.UTF8.GetString(buf, 0, r.Count));
                }
                while (!r.EndOfMessage);
                if (sb.Length > 0) onText(sb.ToString());
            }
        }
        catch
        {
        }
        onClosed();
    }

    private static void SendText(ClientWebSocket ws, string text)
    {
        try
        {
            ws.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, CancellationToken.None).GetAwaiter().GetResult();
        }
        catch
        {
        }
    }

    protected internal override void OnBlock(PcmBlock block)
    {
        if (!_active) return;
        short[] out_ = _resampler.Process(block.Pcm);
        if (_framePos == 0) _frameTime = block.Time;
        foreach (short s in out_)
        {
            _frame[_framePos++] = (byte)s;
            _frame[_framePos++] = (byte)(s >> 8);
            if (_framePos == FrameBytes)
            {
                while (!_queue.TryAdd((_frameTime, (byte[])_frame.Clone()))) _queue.TryTake(out _);
                _framePos = 0;
                _frameTime = block.Time;
            }
        }
    }

    private void SendLoop()
    {
        var silence = new byte[FrameBytes];
        var follow = new StreamDelay();
        while (!Stopping)
        {
            if (!_queue.TryTake(out var f, 1000)) continue;
            ClientWebSocket? a = _audio;
            if (a == null || a.State != WebSocketState.Open) break;
            // A changed delay, in whole 20 ms frames: silent frames go out now, or frames are left out (see StreamDelay).
            int gap = follow.Follow(DelaySeconds, OutRate * 4 / FrameBytes);
            if (follow.Skip(1) == 1) continue;
            try
            {
                for (int i = 0; i < gap; i++) a.SendAsync(silence, WebSocketMessageType.Binary, true, CancellationToken.None).GetAwaiter().GetResult();
                WaitUntil(f.Time + DelaySeconds);
                a.SendAsync(Muted ? silence : f.Data, WebSocketMessageType.Binary, true, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
    }

    protected override void ApplyVolume(int percent)
    {
        if (IsMusicPlatform || _control == null) return;
        SendText(_control, new JsonObject { ["command"] = "volume", ["value"] = percent }.ToJsonString());
    }

    protected override void Stop()
    {
        _active = false;
        foreach (ClientWebSocket? ws in new[] { _audio, _control, _meta })
        {
            try { ws?.Abort(); ws?.Dispose(); } catch { }
        }
    }
}

/// <summary>Streaming linear-interpolation resampler for interleaved stereo 16-bit PCM.</summary>
public sealed class LinearResampler(int inRate, int outRate)
{
    private readonly double _step = (double)inRate / outRate;
    private double _pos;   // index -1 refers to the last frame of the previous block
    private int _lastL, _lastR;

    public short[] Process(ReadOnlySpan<short> input)
    {
        int inFrames = input.Length / 2;
        if (inFrames == 0) return [];
        var out_ = new short[((int)(inFrames / _step) + 2) * 2];
        int o = 0;
        while (_pos < inFrames - 1 + 1e-9)
        {
            int i = (int)Math.Floor(_pos);
            double frac = _pos - i;
            int l0, r0;
            if (i < 0) { l0 = _lastL; r0 = _lastR; }
            else { l0 = input[i * 2]; r0 = input[i * 2 + 1]; }
            int l1 = input[(i + 1) * 2], r1 = input[(i + 1) * 2 + 1];
            if (o + 1 >= out_.Length) break;
            out_[o++] = (short)(l0 + (l1 - l0) * frac);
            out_[o++] = (short)(r0 + (r1 - r0) * frac);
            _pos += _step;
        }
        _pos -= inFrames;
        _lastL = input[(inFrames - 1) * 2];
        _lastR = input[(inFrames - 1) * 2 + 1];
        return out_.AsSpan(0, o).ToArray();
    }
}
