using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Tests;

/// <summary>Who controls a speaker: its own volume, its buttons, and only the devices and speakers that should.</summary>
public class SpeakerControlTests
{
    private static NetworkSession Session(Action<NetOutput, RemoteAction, int>? remote = null)
    {
        var sw = Stopwatch.StartNew();
        return new NetworkSession(new NetworkSessionOptions
        {
            Clock = () => sw.Elapsed.TotalSeconds,
            Identity = PairingIdentity.Create(),
            HttpPort = 0,
            HttpBind = IPAddress.Loopback,
            Remote = remote,
        });
    }

    private static NetDevice Device(string id = "test:1", NetProtocol p = NetProtocol.Dlna) =>
        new(id, "Speaker", p, "127.0.0.1", 0, new Dictionary<string, string>());

    // ------------------------------------------------------------------------------ the speaker's own volume

    private sealed class FakeSpeaker(int? own, double poll = 0) : NetOutput(Device())
    {
        public readonly ConcurrentQueue<int> Sent = new();
        public volatile int Own = own ?? -1;
        public readonly ManualResetEventSlim MayConnect = new(true);

        protected override void Start() => MayConnect.Wait();
        protected override void Stop() { }
        protected override double VolumePollSeconds => poll;
        protected override int? ReadVolume() => Own < 0 ? null : Own;
        protected override void ApplyVolume(int percent) { Sent.Enqueue(percent); Own = percent; }
    }

    /// <summary>A speaker that takes a moment to say that it has stopped, and notes when it's cut short.</summary>
    private sealed class SlowGoodbye() : NetOutput(Device())
    {
        public readonly ManualResetEventSlim Connecting = new(), MayConnect = new(), Ending = new();
        private int _ending;
        public volatile bool CutShort;

        protected override void Start() { Connecting.Set(); MayConnect.Wait(); }
        protected override void Stop()
        {
            if (Interlocked.Increment(ref _ending) > 1) CutShort = true;
            Ending.Set();
            Thread.Sleep(150);
            Interlocked.Decrement(ref _ending);
        }
        protected override void ApplyVolume(int percent) { }
    }

    [Fact]
    public async Task LetGoJustAsItBeginsToPlayASpeakerStillSaysThatItHasStopped()
    {
        // 1.0.0 closed the connection meanwhile, and the next one came while the speaker was still stopping
        using var s = Session();
        var o = new SlowGoodbye();
        o.Attach(s);
        var run = Task.Run(o.Run);
        Assert.True(o.Connecting.Wait(5000));
        var gone = Task.Run(o.Shutdown);
        Assert.True(o.Ending.Wait(5000)); // one thread says goodbye,
        o.MayConnect.Set();               // and the one that connected it finds that nobody wants it any more
        await Task.WhenAll(run, gone).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(o.CutShort);
    }

    private static void Run(NetworkSession s, NetOutput o, int remembered)
    {
        o.Attach(s);
        o.RememberVolume(remembered);
        o.Run();
    }

    [Fact]
    public void PlayingStartsAtTheSpeakersOwnVolume()
    {
        // 0.8.4 sent the speaker whatever volume SoundBeam had last (50 the first time), over the one set on it
        using var s = Session();
        var o = new FakeSpeaker(own: 23);
        int? told = null;
        o.VolumeReported += x => told = x.Volume;
        Run(s, o, remembered: 50);
        Assert.Equal(23, o.Volume);
        Assert.Equal(23, told);
        Thread.Sleep(100);
        Assert.Empty(o.Sent);
    }

    [Fact]
    public void ASpeakerThatCantSayItsVolumeGetsTheOneUsedLast()
    {
        using var s = Session();
        var o = new FakeSpeaker(own: null);
        Run(s, o, remembered: 35);
        Assert.True(SpinWait.SpinUntil(() => o.Sent.Contains(35), 2000));
    }

    [Fact]
    public async Task AVolumeChosenWhileConnectingCounts()
    {
        using var s = Session();
        var o = new FakeSpeaker(own: 60);
        o.MayConnect.Reset();
        o.Attach(s);
        o.RememberVolume(50);
        var run = Task.Run(o.Run);
        o.Volume = 15; // moved in SoundBeam while it was still connecting
        o.MayConnect.Set();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(SpinWait.SpinUntil(() => o.Sent.Contains(15), 2000));
        Assert.Equal(15, o.Volume);
    }

    [Fact]
    public void AChangeOnTheSpeakerShowsUpHereAndIsntSentBack()
    {
        using var s = Session();
        var o = new FakeSpeaker(own: 40, poll: 0.05);
        Run(s, o, remembered: 50);
        o.Own = 55; // someone pressed the speaker's button
        Assert.True(SpinWait.SpinUntil(() => o.Volume == 55, 3000));
        Assert.Empty(o.Sent);
        o.Shutdown();
    }

    [Fact]
    public void AnAnswerFromBeforeTheLastChangeIsIgnored()
    {
        using var s = Session();
        var o = new FakeSpeaker(own: 40, poll: 0.05);
        Run(s, o, remembered: 50);
        o.Volume = 70;
        Assert.True(SpinWait.SpinUntil(() => o.Sent.Contains(70), 2000));
        o.Own = 40; // a slow speaker still says the old volume for a moment
        Thread.Sleep(400);
        Assert.Equal(70, o.Volume);
        o.Shutdown();
    }

    // ------------------------------------------------------------------------------ AirPlay speakers' buttons

    [Theory]
    [InlineData("/ctrl-int/1/volumeup", RemoteAction.VolumeUp, 0)]
    [InlineData("/ctrl-int/1/volumedown", RemoteAction.VolumeDown, 0)]
    [InlineData("/ctrl-int/1/mutetoggle", RemoteAction.ToggleMute, 0)]
    [InlineData("/ctrl-int/1/playpause", RemoteAction.PlayPause, 0)]
    [InlineData("/ctrl-int/1/nextitem", RemoteAction.Next, 0)]
    [InlineData("/ctrl-int/1/setproperty?dmcp.volume=42", RemoteAction.SetVolume, 42)]
    [InlineData("/ctrl-int/1/setproperty?dmcp.volume=400", RemoteAction.SetVolume, 100)]
    [InlineData("/ctrl-int/1/setproperty?dmcp.device-volume=-15.000000", RemoteAction.SetVolume, 50)]
    [InlineData("/ctrl-int/1/setproperty?dmcp.device-volume=-144", RemoteAction.SetVolume, 0)]
    [InlineData("/ctrl-int/1/setproperty?dmcp.device-volume=-30", RemoteAction.SetVolume, 0)]
    [InlineData("/ctrl-int/1/setproperty?dmcp.device-volume=0", RemoteAction.SetVolume, 100)]
    public void RemoteCommandsAreRead(string target, RemoteAction action, int volume) =>
        Assert.Equal((action, volume), RemoteControl.Parse(target));

    [Theory]
    [InlineData("/ctrl-int/1/setproperty?dmcp.volume=NaN")]
    [InlineData("/ctrl-int/1/setproperty?dmcp.volume=")]
    [InlineData("/ctrl-int/1/setproperty")]
    [InlineData("/ctrl-int/1/quitapp")]
    [InlineData("/login")]
    public void OtherRemoteCommandsAreIgnored(string target) => Assert.Null(RemoteControl.Parse(target));

    private static string Ask(int port, string target, string? remote)
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        NetworkStream n = c.GetStream();
        n.ReadTimeout = 5000;
        n.Write(Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: pc\r\n{(remote != null ? $"Active-Remote: {remote}\r\n" : "")}\r\n"));
        var buf = new byte[1024];
        int got = n.Read(buf);
        return Encoding.ASCII.GetString(buf, 0, got).Split("\r\n")[0];
    }

    [Fact]
    public void OnlyTheSpeakerOfASessionIsListenedTo()
    {
        var output = new AirPlayOutput(Device("airplay:AABB", NetProtocol.AirPlay));
        var did = new ConcurrentQueue<(RemoteAction, int)>();
        using var r = new RemoteControl("0123456789ABCDEF", (from, id) => id == output.RemoteId && from.Equals(IPAddress.Loopback) ? output : null,
            (_, a, v) => did.Enqueue((a, v)), _ => { }, IPAddress.Loopback);
        Assert.Equal("HTTP/1.1 204 No Content", Ask(r.Port, "/ctrl-int/1/volumeup", output.RemoteId));
        Assert.Equal([(RemoteAction.VolumeUp, 0)], did.ToArray());
        Assert.Equal("HTTP/1.1 200 OK", Ask(r.Port, "/ctrl-int/1/getproperty?properties=dmcp.volume", output.RemoteId));
        // Anyone else on the network: no number, or a wrong one
        Assert.Equal("HTTP/1.1 403 Forbidden", Ask(r.Port, "/ctrl-int/1/volumeup", null));
        Assert.Equal("HTTP/1.1 403 Forbidden", Ask(r.Port, "/ctrl-int/1/setproperty?dmcp.volume=100", "1"));
        Assert.Single(did);
    }

    [Fact]
    public void TheRemoteNumberCantBeGuessed()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => new AirPlayOutput(Device("airplay:AABB", NetProtocol.AirPlay)).RemoteId).ToHashSet();
        Assert.Equal(50, ids.Count);
    }

    // ------------------------------------------------------------------------------ the stream

    private static (HttpStatusCode Status, int Bytes) Fetch(NetworkSession s, string path, double seconds)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var resp = http.Send(new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{s.HttpPort}{path}"), HttpCompletionOption.ResponseHeadersRead);
        if (!resp.IsSuccessStatusCode) return (resp.StatusCode, 0);
        using var body = resp.Content.ReadAsStream();
        var buf = new byte[1 << 16];
        int total = 0;
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < seconds && total < 5 * 176_400)
        {
            int n = body.Read(buf);
            if (n <= 0) break;
            total += n;
        }
        return (resp.StatusCode, total);
    }

    [Fact]
    public void NobodyWithoutTheKeyCanListenIn()
    {
        using var s = Session();
        Assert.Equal(HttpStatusCode.NotFound, Fetch(s, "/stream.wav", 1).Status);
        Assert.Equal(HttpStatusCode.NotFound, Fetch(s, "/" + new string('0', 32) + "/stream.wav", 1).Status);
        Assert.Contains("/" + s.Key + "/stream.wav", s.WavUrlFor("127.0.0.1"));
        Assert.Equal(32, s.Key.Length);
        using var other = Session();
        Assert.NotEqual(s.Key, other.Key);
    }

    [Fact]
    public void ASpeakerGetsAFullBufferAtOnce()
    {
        // A Chromecast fed just as the sound comes plays for a second, then stops to buffer for twenty
        using var s = Session();
        var block = new short[441 * 2];
        for (int i = 0; i < 200; i++) s.Write(new PcmBlock(block, i * 0.01)); // two seconds so far
        var (status, bytes) = Fetch(s, $"/{s.Key}/stream.wav", 2);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.InRange(bytes / 176_400.0, HttpStreamServer.HeadStart - 0.2, HttpStreamServer.HeadStart + 0.3);
    }

    [Fact]
    public void ARequestThatTricklesInIsCutOff()
    {
        // Someone who sends a request bit by bit can't keep the speakers' places busy
        using var session = Session();
        using var s = new HttpStreamServer(session) { RequestWithin = 400 };
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, s.Start(0));
        var sw = Stopwatch.StartNew();
        Assert.ThrowsAny<IOException>(() => { while (sw.Elapsed.TotalSeconds < 5) { c.GetStream().WriteByte((byte)'A'); Thread.Sleep(40); } });
        Assert.InRange(sw.Elapsed.TotalSeconds, 0.3, 3);
    }

    // ------------------------------------------------------------------------------ speakers' answers

    [Fact]
    public void AnEndlessAnswerIsAnError()
    {
        // Something that calls itself a speaker and never stops answering doesn't fill the PC's memory
        void Endless(string address, int port, Action<int> ask)
        {
            var l = new TcpListener(IPAddress.Parse(address), port);
            l.Start();
            new Thread(() => { try { using var c = l.AcceptTcpClient(); byte[] some = Encoding.ASCII.GetBytes(new string('x', 8192)); while (true) c.GetStream().Write(some); } catch { } }) { IsBackground = true }.Start();
            Assert.ThrowsAny<IOException>(() => ask(((IPEndPoint)l.LocalEndpoint).Port));
            l.Stop();
        }
        Endless("127.0.0.1", 0, p => { using var r = new RtspConnection("127.0.0.1", p); r.Connect(); r.Request("OPTIONS", "*"); });
        Endless("127.0.0.10", HeosClient.Port, _ => { using var h = new HeosClient("127.0.0.10").Connect(); h.Players(); });
    }

    [Fact]
    public void OnlyTheDeviceThatAnsweredIsAskedForItsDescription()
    {
        IPAddress speaker = IPAddress.Parse("192.168.1.20");
        Assert.True(Ssdp.IsFrom("http://192.168.1.20:1400/xml/device_description.xml", speaker));
        Assert.False(Ssdp.IsFrom("http://192.168.1.1/admin", speaker));
        Assert.False(Ssdp.IsFrom("https://192.168.1.20/d.xml", speaker));
        Assert.False(Ssdp.IsFrom("file:///C:/Windows/win.ini", speaker));
        Assert.False(Ssdp.IsFrom("not a url", speaker));
    }

    [Fact]
    public void CommandsOnlyGoToTheSpeakerItself()
    {
        const string xml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0"><device><friendlyName>Den</friendlyName><UDN>uuid:1</UDN><serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType><controlURL>/AVTransport/Control</controlURL></service>
            <service><serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType><controlURL>http://192.168.1.1/setup.cgi</controlURL></service>
            </serviceList></device></root>
            """;
        UpnpRenderer r = Ssdp.Parse(xml, "http://192.168.1.20:1400/d.xml")!;
        Assert.Equal("http://192.168.1.20:1400/AVTransport/Control", r.AvTransportUrl);
        Assert.Null(r.RenderingControlUrl); // it pointed at the router
    }

    [Fact]
    public void RepliesAreReadWhateverTheirPrefix()
    {
        Assert.Equal("42", Upnp.Value("<s:Envelope><u:GetVolumeResponse><CurrentVolume>42</CurrentVolume></u:GetVolumeResponse></s:Envelope>", "CurrentVolume"));
        Assert.Equal("42", Upnp.Value("<u:CurrentVolume dt:dt=\"ui2\"> 42 </u:CurrentVolume>", "CurrentVolume"));
        Assert.Null(Upnp.Value("<CurrentVolumeDB>42</CurrentVolumeDB>", "CurrentVolume"));
        string meta = Upnp.Value("<TrackMetaData>&lt;DIDL-Lite&gt;&lt;dc:title&gt;Rock &amp;amp; Roll&lt;/dc:title&gt;&lt;/DIDL-Lite&gt;</TrackMetaData>", "TrackMetaData")!;
        Assert.Equal("Rock & Roll", Upnp.Value(meta, "title"));
    }

    [Fact]
    public void HeosRepliesAreRead()
    {
        var reply = (JsonObject)JsonNode.Parse("""{"heos":{"command":"player/get_volume","result":"success","message":"pid=-12&level=33"}}""")!;
        Assert.Equal("33", HeosClient.Arg(reply, "level"));
        Assert.Null(HeosClient.Arg(reply, "state"));
    }
}
