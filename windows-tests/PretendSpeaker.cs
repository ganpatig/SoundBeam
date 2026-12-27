using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using SoundBeam.Speakers;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Tests;

/// <summary>
/// An AirPlay speaker on this PC, for the tests: it speaks AirPlay 1 over real sockets, counts the sound that reaches
/// it, and, like a Sonos Move 2, answers every volume it's sent by saying it back over the remote control channel.
/// </summary>
sealed class PretendSpeaker : IDisposable
{
    readonly IPAddress address;
    readonly TcpListener listener;
    readonly UdpClient sound, control;
    readonly ConcurrentBag<TcpClient> open = new();
    readonly HttpClient http;
    string remoteId = "";
    /// <summary>The connection it plays for: when that ends, so does the music.</summary>
    volatile TcpClient? playsFor;
    /// <summary>The connection that was last told to stop.</summary>
    volatile TcpClient? goodbye;
    volatile bool disposed;

    public string Name { get; }
    /// <summary>Says each volume back this many ms after getting it (null: never).</summary>
    public int? Echo { get; set; } = 120;
    /// <summary>Takes this long over every request.</summary>
    public int SlowMs { get; set; }
    /// <summary>Takes this long to stop once it's told to.</summary>
    public volatile int StopMs;
    public bool Refuses { get; set; }
    /// <summary>Its volume (0-100), and every volume it was sent.</summary>
    public volatile int Volume = -1;
    public readonly ConcurrentQueue<(int Volume, double At)> Sent = new();
    /// <summary>When the first and the latest sound arrived (<see cref="LoopbackFeed.Now"/>).</summary>
    public double FirstSound = double.NaN, LastSound = double.NaN;
    /// <summary>Connections that began while another still played: some speakers refuse that, others fall silent.</summary>
    public int Overlaps;
    public readonly List<string> OverlapStory = new();
    public int Sessions, Packets;
    public volatile bool Playing;
    public Func<int> RemotePort = () => 0;

    /// <param name="number">Each has an address of its own, 127.0.0.(number + 1), as speakers in a home do.</param>
    public PretendSpeaker(string name, int number)
    {
        Name = name;
        address = new IPAddress([127, 0, 0, (byte)(number + 1)]);
        listener = new TcpListener(address, 0);
        sound = new UdpClient(new IPEndPoint(address, 0));
        control = new UdpClient(new IPEndPoint(address, 0));
        http = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (c, stop) =>
            {
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                s.Bind(new IPEndPoint(address, 0)); // a speaker's buttons count only from its own address
                await s.ConnectAsync(c.DnsEndPoint, stop);
                return new NetworkStream(s, ownsSocket: true);
            },
        });
        listener.Start();
        new Thread(Accept) { IsBackground = true }.Start();
        new Thread(Hear) { IsBackground = true }.Start();
    }

    public NetDevice Device => new("airplay:" + Name, Name, NetProtocol.AirPlay, address.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port, new Dictionary<string, string>());

    void Accept()
    {
        try
        {
            while (true)
            {
                var c = listener.AcceptTcpClient();
                c.NoDelay = true;
                open.Add(c);
                new Thread(() => { try { Serve(c); } catch { } finally { if (playsFor == c) Playing = false; c.Dispose(); } }) { IsBackground = true }.Start();
            }
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    void Hear()
    {
        try
        {
            while (true)
            {
                IPEndPoint? from = null;
                sound.Receive(ref from);
                double now = LoopbackFeed.Now;
                if (double.IsNaN(FirstSound)) FirstSound = now;
                LastSound = now;
                Interlocked.Increment(ref Packets);
            }
        }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Whether it plays for another connection than this one. One that was closed without a word before doesn't count, even if
    /// the thread that serves it hasn't noticed yet: on a busy PC that takes a while.
    /// </summary>
    bool StillPlaysFor(TcpClient c)
    {
        var old = playsFor;
        if (!Playing || old == null || old == c) return false;
        string? why = goodbye == old ? "it's still stopping" : IsOpen(old) ? "the old connection is open" : null;
        if (why != null) lock (OverlapStory) OverlapStory.Add(why);
        return why != null;
    }

    /// <summary>What Windows says about a connection to this speaker: open until the other side has closed it.</summary>
    static bool IsOpen(TcpClient c)
    {
        try
        {
            EndPoint? here = c.Client.LocalEndPoint, there = c.Client.RemoteEndPoint;
            return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Any(t => t.State == TcpState.Established && t.LocalEndPoint.Equals(here) && t.RemoteEndPoint.Equals(there));
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or NullReferenceException) { return false; } // closed here too
    }

    void Serve(TcpClient c)
    {
        var s = c.GetStream();
        var head = new StringBuilder();
        while (true)
        {
            head.Clear();
            while (!head.ToString().EndsWith("\r\n\r\n"))
            {
                int b = s.ReadByte();
                if (b < 0) return;
                head.Append((char)b);
            }
            string h = head.ToString();
            string Header(string n) => Regex.Match(h, "(?im)^" + n + @":\s*(.*?)\r").Groups[1].Value;
            var body = new byte[int.TryParse(Header("Content-Length"), out int len) ? len : 0];
            s.ReadExactly(body);
            if (Header("Active-Remote") is { Length: > 0 } id) remoteId = id;
            if (SlowMs > 0) Thread.Sleep(SlowMs);
            string method = h.Split(' ')[0], extra = "";
            int status = 200;
            switch (method)
            {
                case "ANNOUNCE" when StillPlaysFor(c) && Interlocked.Increment(ref Overlaps) > 0:
                    break;
                case "ANNOUNCE" when Refuses:
                    status = 453;
                    break;
                case "SETUP":
                    extra = $"Transport: RTP/AVP/UDP;unicast;mode=record;server_port={Port(sound)};control_port={Port(control)};timing_port=0\r\nSession: 1\r\n";
                    break;
                case "RECORD":
                    Interlocked.Increment(ref Sessions);
                    FirstSound = LastSound = double.NaN;
                    playsFor = c;
                    Playing = true;
                    break;
                case "SET_PARAMETER" when Encoding.ASCII.GetString(body) is var t && t.StartsWith("volume:"):
                    double db = double.Parse(t[7..].Trim(), CultureInfo.InvariantCulture);
                    Volume = db <= -100 ? 0 : (int)Math.Round((db + 30) / 30 * 100);
                    Sent.Enqueue((Volume, LoopbackFeed.Now));
                    if (Echo is { } ms) _ = Say(db, ms);
                    break;
                case "TEARDOWN":
                    goodbye = c;
                    if (StopMs > 0) Thread.Sleep(StopMs);
                    if (playsFor == c) Playing = false;
                    break;
            }
            s.Write(Encoding.ASCII.GetBytes($"RTSP/1.0 {status} OK\r\nCSeq: {Header("CSeq")}\r\n{extra}Content-Length: 0\r\n\r\n"));
        }
    }

    static int Port(UdpClient u) => ((IPEndPoint)u.Client.LocalEndPoint!).Port;

    /// <summary>Tells the sender a volume, as its buttons and its own app do too.</summary>
    async Task Say(double db, int after)
    {
        await Task.Delay(after);
        if (disposed || !Playing && after == 0) return;
        var r = new HttpRequestMessage(HttpMethod.Get, string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{RemotePort()}/ctrl-int/1/setproperty?dmcp.device-volume={db:F6}"));
        r.Headers.TryAddWithoutValidation("Active-Remote", remoteId);
        try { await http.SendAsync(r); } catch (HttpRequestException) { }
    }

    /// <summary>Someone presses a button on the speaker.</summary>
    public Task Press(int volume)
    {
        Volume = volume;
        return Say(-30 + 30.0 * volume / 100, 0);
    }

    /// <summary>Its power is cut for a moment: every connection ends without a word.</summary>
    public void Drop()
    {
        Playing = false;
        foreach (var c in open) try { c.Client.Close(0); } catch { }
        open.Clear();
    }

    public void Dispose()
    {
        disposed = true;
        listener.Stop();
        Drop();
        sound.Dispose();
        control.Dispose();
    }
}

/// <summary>A quiet hum in real time, instead of this PC's sound.</summary>
sealed class Hum(Action<PcmBlock> write) : ISoundSource
{
    readonly CancellationTokenSource stop = new();
    public Equalizer Eq { get; } = new(LoopbackFeed.Rate);
    public WavRecorder? Recorder { get; set; }
    public string? OutputId => null;
    public event Action<string?>? OutputChanged { add { } remove { } }
    Func<bool>? hurry;
    Action<PcmBlock>? atOnce;
    public void AtOnce(Func<bool> wanted, Action<PcmBlock> sink) => (hurry, atOnce) = (wanted, sink);
    public bool Plays => true;

    public void Start() => new Thread(() =>
    {
        double next = LoopbackFeed.Now;
        while (!stop.IsCancellationRequested)
        {
            var pcm = new short[882];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i * 7 % 200 - 100);
            write(new PcmBlock(pcm, next));
            if (hurry?.Invoke() == true) atOnce!(new PcmBlock(pcm, next));
            next += 0.01;
            double wait = next - LoopbackFeed.Now;
            if (wait > 0) Thread.Sleep((int)(wait * 1000));
        }
    }) { IsBackground = true }.Start();

    public void Dispose() => stop.Cancel();
}

/// <summary>A PC with SoundBeam and some pretend speakers. Nothing real is searched, played, muted or pressed.</summary>
sealed class PretendPc : IDisposable
{
    public readonly Settings Settings = new() { Name = "Test PC" };
    public readonly SpeakerEngine Engine;
    public readonly PretendSpeaker[] Speakers;

    /// <summary>Done when the music has paused, when it has to.</summary>
    public Task Pausing = Task.CompletedTask;

    readonly bool shares;

    public PretendPc(params string[] names) : this(names.Select((n, i) => new PretendSpeaker(n, i)).ToArray(), false) { }

    /// <summary>Another device in the same home: it finds the same speakers.</summary>
    public PretendPc(PretendPc other) : this(other.Speakers, true) { }

    PretendPc(PretendSpeaker[] speakers, bool shares)
    {
        Speakers = speakers;
        this.shares = shares;
        Engine = new SpeakerEngine(Settings, new EngineParts
        {
            Sound = w => new Hum(w), Volume = (_, _, _) => null, Search = found =>
            {
                var all = Speakers.Select(s => s.Device).ToList();
                found(all);
                return all;
            },
            Keys = false, Media = false, PauseMusic = () => Pausing, HttpBind = IPAddress.Loopback, HttpPort = 0,
        });
        if (!shares) foreach (var s in Speakers) s.RemotePort = () => Engine.RemotePort;
        Engine.Search().Wait();
    }

    public string Id(int i) => Engine.List().First(v => v.Name == Speakers[i].Name).Id;
    public SpeakerView View(int i) => Engine.List().First(v => v.Name == Speakers[i].Name);

    /// <summary>What the list says and what the speakers really do, for a failure's message.</summary>
    public string Story => string.Join("; ", Speakers.Select((s, i) => $"{s.Name}: {(View(i).On ? "on" : "off")} {View(i).State} {View(i).Problem}, really {(s.Playing ? "playing" : "silent")}, {s.Sessions} sessions, {s.Overlaps} overlaps{string.Concat(s.OverlapStory.Select(o => $" ({o})"))}"));

    /// <summary>Waits until it's so, or fails saying what never happened.</summary>
    public static void Until(Func<bool> so, double seconds = 8, [CallerArgumentExpression(nameof(so))] string? what = null)
    {
        var sw = Stopwatch.StartNew();
        while (!so())
        {
            if (sw.Elapsed.TotalSeconds > seconds) Assert.Fail($"after {seconds} s still not: {what}");
            Thread.Sleep(5);
        }
    }

    public void PlayOn(int i)
    {
        Engine.Play(Id(i));
        Until(() => View(i).State == SpeakerState.Playing);
    }

    public void Dispose()
    {
        Engine.Dispose();
        if (!shares) foreach (var s in Speakers) s.Dispose();
    }

    [ModuleInitializer]
    internal static void OwnSettings() =>
        Settings.FileOverride = Path.Combine(Path.GetTempPath(), "soundbeam-tests-" + Guid.NewGuid().ToString("N")[..8], "settings.json");
}
