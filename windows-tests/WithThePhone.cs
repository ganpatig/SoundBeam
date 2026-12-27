using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using SoundBeam.Speakers;
using SoundBeam.Speakers.Audio;
using static SoundBeam.Tests.PretendPc;

namespace SoundBeam.Tests;

/// <summary>
/// This PC's real code and the real phone app together, over a real network. The app runs on an emulated phone, for which this
/// PC is 10.0.2.2 (OnAPhone.kt, "pc"). Each side has its own pretend speaker by the same name; the pretend headphones are here.
/// Only when asked for: SOUNDBEAM_PHONE is the file for the report.
/// </summary>
public class WithThePhone
{
    static readonly string? Report = Environment.GetEnvironmentVariable("SOUNDBEAM_PHONE");
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static void Say(string what) => File.AppendAllText(Report!, $"PC    {Clock.Elapsed.TotalSeconds,5:0.0} s  {what}\n");

    [Fact]
    public void SpeakersAndHeadphonesMoveBetweenThem()
    {
        if (string.IsNullOrEmpty(Report) || Environment.GetEnvironmentVariable("SOUNDBEAM_FILM") != null) return;
        try { Together(); }
        catch (Exception e) { Say("FAILED " + e.Message); throw; }
    }

    /// <summary>
    /// A film on this PC that's heard on the phone (OnAPhone.kt, "listen"): from Windows' own capture, by the way without waiting.
    /// The film is a tick at -75 dB every fifth of a second: nothing to hear. SOUNDBEAM_FILM is how many seconds it takes.
    /// </summary>
    [Fact]
    public async Task AFilmHereIsHeardThere()
    {
        if (string.IsNullOrEmpty(Report) || !int.TryParse(Environment.GetEnvironmentVariable("SOUNDBEAM_FILM"), out int seconds)) return;
        var phone = new Speakers.Discovery.NetDevice("live:phone", "Phone", Speakers.Discovery.NetProtocol.Live, "127.0.0.1", 22890, new Dictionary<string, string>());
        using var engine = new SpeakerEngine(new Settings { Name = "Laptop" }, new EngineParts
        {
            Sound = w => new LoopbackFeed(w, Say), Volume = (_, _, _) => null, Search = found => { found([phone]); return [phone]; },
            Keys = false, Media = false, PauseMusic = () => Task.CompletedTask, HttpBind = IPAddress.Loopback, HttpPort = 0,
        });
        await engine.Search();
        using var film = new QuietFilm();
        engine.Play(engine.List().Single().Id);
        Until(() => engine.List().Single().State == SpeakerState.Playing);
        Say("the phone plays");
        for (int i = 0; i < seconds; i++) { await Task.Delay(1000); Assert.Equal(SpeakerState.Playing, engine.List().Single().State); }
        engine.PlayHere();
        await Task.Delay(500);
        Say("over");
    }

    /// <summary>Plays on this PC's real output: silence with a tick at -75 dB every fifth of a second. Nobody can hear that, but Windows hands it over like any film.</summary>
    sealed class QuietFilm : IDisposable
    {
        volatile bool over;
        readonly Thread player;

        public QuietFilm()
        {
            player = new Thread(Play) { IsBackground = true };
            player.Start();
        }

        unsafe void Play()
        {
            var en = (CoreAudio.IMMDeviceEnumerator)new CoreAudio.MMDeviceEnumeratorCom();
            var client = CoreAudio.Activate<CoreAudio.IAudioClient>(CoreAudio.DefaultOutput(en)!);
            client.GetMixFormat(out IntPtr mix); // Windows' own format: 32-bit float
            int rate = System.Runtime.InteropServices.Marshal.ReadInt32(mix, 4), channels = System.Runtime.InteropServices.Marshal.ReadInt16(mix, 2);
            client.Initialize(0, 0, 1_000_000, 0, mix, IntPtr.Zero);
            client.GetBufferSize(out uint size);
            Guid id = typeof(OutputLag.IAudioRenderClient).GUID;
            client.GetService(ref id, out object service);
            var render = (OutputLag.IAudioRenderClient)service;
            long at = 0;
            for (bool runs = false; !over; Thread.Sleep(20))
            {
                client.GetCurrentPadding(out uint waiting);
                uint room = size - waiting;
                if (room > 0)
                {
                    render.GetBuffer(room, out IntPtr data);
                    var pcm = new Span<float>((void*)data, (int)room * channels);
                    pcm.Clear();
                    for (int i = 0; i < room; i++) if ((at + i) % (rate / 5) == 0) pcm.Slice(i * channels, channels).Fill(1.7e-4f);
                    render.ReleaseBuffer(room, 0);
                    at += room;
                }
                if (!runs) { client.Start(); runs = true; }
            }
            client.Stop();
        }

        public void Dispose() { over = true; player.Join(); }
    }

    static double Time(Action what)
    {
        double t = Clock.Elapsed.TotalSeconds;
        what();
        return Clock.Elapsed.TotalSeconds - t;
    }

    static void Together()
    {
        using var buds = new SharedBuds();
        using var pc = new PretendPc("Kitchen");
        (pc.Settings.Name, pc.Settings.Id, pc.Settings.Code) = ("Laptop", "id-laptop", "K7Q2-M9XP-4HDT");
        var hub = new Hub(pc.Settings, new WifiOnly(new Net(pc.Settings, Net.Port, IPAddress.Loopback)), buds) { SoundOnSpeakers = () => pc.Engine.SoundOnSpeakers };
        var news = new List<string>();
        hub.Notify += n => { lock (news) news.Add(n.Title + ": " + n.Text); };
        buds.Changed = hub.HeadphonesChanged;
        hub.Attach(pc.Engine);
        hub.Watch(true);
        Say("waiting for the phone");
        Until(() => hub.Peers.Any(p => p.Here), 110);
        string phone = hub.Peers.First(p => p.Here).Name;
        Say($"\"{phone}\" is here");

        // ---- speakers: the phone plays
        Until(() => pc.View(0).PeerName == phone, 60);
        Assert.False(pc.View(0).On);
        Until(() => pc.View(0).Volume == 40, 20);
        Say("sees that the phone plays on Kitchen, at 40");
        for (int v = 20; v <= 64; v += 4)
        {
            pc.Engine.SetVolume(pc.Id(0), v);
            Assert.Equal(v, pc.View(0).Volume); // the slider stays under the finger
            Thread.Sleep(25);
        }
        for (int i = 0; i < 60; i++) { Assert.Equal(64, pc.View(0).Volume); Thread.Sleep(20); }
        Say("dragged the phone's speaker to 64; the slider never jumped");
        Until(() => pc.View(0).Volume == 74, 30);
        Say("sees two presses of the phone's volume key: 74");
        Thread.Sleep(500);
        double took = Time(() => pc.PlayOn(0));
        Until(() => pc.Speakers[0].Playing && pc.View(0).PeerName == null);
        Say($"took Kitchen from the phone: plays after {took:0.0} s");
        Until(() => pc.Speakers[0].Volume == 30 && pc.View(0).Volume == 30, 40);
        Say("the phone turned this PC's speaker to 30");
        Until(() => !pc.Engine.Playing, 40);
        Assert.Contains(phone, pc.Engine.Notice);
        Until(() => pc.View(0).PeerName == phone, 20);
        Say($"the phone took it back. The note here: {pc.Engine.Notice}");
        Until(() => pc.View(0).PeerName == null, 30);

        // ---- headphones: they're on the phone
        Until(() => hub.Peers.Any(p => p.Here && p.Has(SharedBuds.Mac)), 60);
        Say("sees that the phone has the headphones");
        took = Time(() =>
        {
            hub.SetPlaying(true);
            hub.PlaybackStarted(pressed: true);
            Until(() => buds.On == "pc", 15);
        });
        Say($"play pressed here: the headphones are here after {took:0.0} s ({buds.Story})");
        Assert.True(buds.Story.IndexOf("phone pauses") is >= 0 and var a && a < buds.Story.IndexOf("phone lets go"), "it pauses first: " + buds.Story);
        Until(() => hub.Moving == null && !hub.Peers.Any(p => p.Has(SharedBuds.Mac)));
        hub.SetPlaying(false);
        buds.Forget();
        buds.Step = 1; // the phone presses play
        Until(() => buds.On == "phone", 20);
        Assert.True(buds.Story.IndexOf("pc pauses") is >= 0 and var b && b < buds.Story.IndexOf("pc lets go"), "it pauses first: " + buds.Story);
        Until(() => hub.Moving == null && hub.Peers.Any(p => p.Has(SharedBuds.Mac)), 10);
        Say($"play pressed on the phone: they went there ({buds.Story})");
        buds.Step = 2; // the phone has a call
        Until(() => hub.Peers.Any(p => p.Call), 20);
        hub.SetPlaying(true);
        hub.PlaybackStarted(pressed: true);
        Until(() => { lock (news) return news.Any(n => n.Contains("on a call")); }, 15);
        Assert.Equal("phone", buds.On);
        lock (news) Say("play pressed here during the phone's call: they stay there. The note: " + news.Last(n => n.Contains("on a call")));
        Until(() => hub.Moving == null);
        took = Time(() => Assert.True(hub.Bring(SharedBuds.Mac).Wait(20_000) && buds.On == "pc", buds.Story));
        Say($"tapped here: they come all the same, after {took:0.0} s");
        buds.Step = 3; // done
        Thread.Sleep(1500);
        hub.Dispose();
        Say("ALL PASSED");
    }

    /// <summary>The real link, without this PC's Bluetooth: an emulated phone has none that it could reach.</summary>
    sealed class WifiOnly(Net net) : ILink
    {
        public string SelfId => net.SelfId;
        public event Action<JsonObject, Via>? Received { add => net.Received += value; remove => net.Received -= value; }
        public event Action? NetworkChanged { add => net.NetworkChanged += value; remove => net.NetworkChanged -= value; }
        public event Action<string>? HeadsetHeard { add { } remove { } }
        public Func<IEnumerable<string>> Macs { set => net.Macs = value; }
        public void Tell(JsonObject m, bool nearby = false) => net.Tell(m);
        public void Send(JsonObject m, string id, bool nearby = false) => net.Send(m, id);
        public void Listen(bool nearby) { }
        public void WatchFor(IReadOnlyList<string> headsets) { }
        public void CodeChanged() => net.CodeChanged();
        public TimeSpan? ClockOff => net.ClockOff;
        public void Dispose() => net.Dispose();
    }

    /// <summary>One pair of headphones that connects to one device at a time. The phone reaches it over TCP: a word, and a line back.</summary>
    sealed class SharedBuds : IHeadphones, IDisposable
    {
        public const string Mac = "A1B2C3D4E5F6";
        readonly TcpListener listener = new(IPAddress.Loopback, 47899);
        readonly List<string> story = new();
        volatile string? on = "phone";
        public volatile int Step;
        public Action Changed = () => { };

        public SharedBuds()
        {
            listener.Start();
            new Thread(() =>
            {
                try
                {
                    while (true)
                    {
                        using var c = listener.AcceptTcpClient();
                        using var r = new StreamReader(c.GetStream());
                        using var w = new StreamWriter(c.GetStream()) { AutoFlush = true, NewLine = "\n" };
                        w.WriteLine(r.ReadLine() switch
                        {
                            "on" => on ?? "nobody",
                            "connect" => Attach("phone").ToString(),
                            "disconnect" => Detach("phone").ToString(),
                            "pause" => Note("phone pauses").ToString(),
                            "step" => Step.ToString(),
                            _ => "?",
                        });
                    }
                }
                catch (SocketException) { }
            }) { IsBackground = true }.Start();
        }

        public string? On => on;
        public string Story { get { lock (story) return string.Join(", ", story); } }
        public void Forget() { lock (story) story.Clear(); }
        bool Note(string what) { lock (story) story.Add(what); return true; }

        bool Attach(string who)
        {
            lock (listener)
            {
                if (on != null && on != who) return false;
                on = who;
            }
            Note(who + " has them");
            if (who == "pc") Changed();
            return true;
        }

        bool Detach(string who)
        {
            lock (listener) if (on == who) on = null;
            Note(who + " lets go");
            if (who == "pc") Changed();
            return true;
        }

        public List<Headset> List() => [new Headset(Mac, "Buds", on == "pc", []) { Worn = true, OutputId = on == "pc" ? "out" : null }];
        public async Task<bool> Connect(string mac, bool deep) { await Task.Delay(150); return Attach("pc"); }
        public async Task<bool> Disconnect(string mac) { await Task.Delay(120); return Detach("pc"); }
        public Task PauseMusic() { Note("pc pauses"); return Task.CompletedTask; }
        public void Dispose() => listener.Stop();
    }
}
