using System.Net.Http;
using System.Diagnostics;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers;

/// <summary>Silent checks of the speaker features, for testing: nothing here plays on any speaker.</summary>
static class SpeakerCli
{
    public static int Run(string[] a)
    {
        var lines = new List<string>();
        void Line(string s) { lock (lines) lines.Add($"{DateTime.Now:HH:mm:ss.fff} {s}"); }
        string outFile = a[^1];
        try
        {
            switch (a[0])
            {
                case "--speakers-scan": // --speakers-scan out.txt
                {
                    var sw = Stopwatch.StartNew();
                    var devices = NetworkDiscovery.Scan(log: Line);
                    Line($"scan took {sw.ElapsedMilliseconds} ms, {devices.Count} devices");
                    foreach (var d in devices) Line($"  {d.Protocol,-9} {d.Name} @ {d.Host}:{d.Port} id={d.Id} model={d.Model}");
                    foreach (var s in NetSpeakers.Group(devices))
                        Line($"speaker {s.Id} \"{s.Name}\": {string.Join(", ", s.Options.Select(o => NetSpeakers.Title(o.Protocol)))}");
                    break;
                }
                case "--speakers-mic": // --speakers-mic seconds out.txt: opens the microphone the sync uses, keeps no sound
                {
                    double seconds = double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                    using var mic = Sync.Microphone.Start(Line);
                    double t0 = LoopbackFeed.Now;
                    Thread.Sleep(TimeSpan.FromSeconds(seconds));
                    double took = LoopbackFeed.Now - t0;
                    var rec = mic.Recording;
                    int n = rec.Count;
                    double span = rec.TimeOf(n - 1) - rec.TimeOf(0);
                    Line($"{mic.Name}: {n} frames in {took:0.000} s = {n / took:0} frames/s (rate {rec.Rate})");
                    Line($"time stamps: first to last frame {span:0.0000} s, frames say {(n - 1) / (double)rec.Rate:0.0000} s; first frame {(rec.TimeOf(0) - t0) * 1000:0.0} ms after start");
                    Line($"loudest sample {rec.Peak:0.0000}{(rec.Peak == 0 ? " (only silence: Windows may be keeping the microphone from apps)" : "")}");
                    var d = Sync.ChirpDetector.Find(rec.Slice(0, n), rec.Rate);
                    Line($"test sound found in room noise: {d.Found} (clarity {d.Snr:0.0})");
                    break;
                }
                case "--speakers-capture": // --speakers-capture seconds out.wav log.txt
                {
                    double seconds = double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                    long blocks = 0, frames = 0;
                    double firstTime = double.NaN, lastEnd = double.NaN, worstJump = 0;
                    float peak = 0;
                    using var feed = new LoopbackFeed(b =>
                    {
                        blocks++;
                        frames += b.Frames;
                        if (double.IsNaN(firstTime)) firstTime = b.Time;
                        else worstJump = Math.Max(worstJump, Math.Abs(b.Time - lastEnd));
                        lastEnd = b.Time + (double)b.Frames / LoopbackFeed.Rate;
                        foreach (short v in b.Pcm) peak = Math.Max(peak, Math.Abs(v / 32768f));
                    }, Line);
                    feed.OutputChanged += id => Line("output: " + (id ?? "none"));
                    feed.Recorder = new WavRecorder(a[2]);
                    feed.Start();
                    double t0 = LoopbackFeed.Now;
                    Thread.Sleep(TimeSpan.FromSeconds(seconds));
                    double took = LoopbackFeed.Now - t0;
                    var rec = feed.Recorder;
                    feed.Recorder = null;
                    rec?.Dispose();
                    Line($"{blocks} blocks, {frames} frames in {took:0.000} s = {frames / took:0} frames/s (expect {LoopbackFeed.Rate})");
                    Line($"block times: span {lastEnd - firstTime:0.000} s, worst jump between blocks {worstJump * 1000:0.000} ms, peak {peak:0.000}");
                    Line($"recorded {rec?.Length.TotalSeconds:0.00} s to {a[2]}");
                    break;
                }
                case "--speakers-keys": // --speakers-keys out.txt: takes the volume keys, presses them like a keyboard does, and
                {                       // checks that SoundBeam gets every press and that Windows' own volume stays where it is. Silent.
                    int steps = 0, mutes = 0;
                    var (level0, muted0) = PcLevel();
                    using (var k = new VolumeKeys(n => { Interlocked.Add(ref steps, n); Line($"  {n:+0;-0}"); }, () => Interlocked.Increment(ref mutes), Line))
                    {
                        k.Hold(true);
                        Line($"keys held: {k.Held}");
                        for (int i = 0; i < 10; i++) { Press(0xAF); Thread.Sleep(20); }
                        for (int i = 0; i < 4; i++) { Press(0xAE); Thread.Sleep(20); }
                        Press(0xAD);
                        Thread.Sleep(400);
                        var (level1, muted1) = PcLevel();
                        Line($"10 up, 4 down, 1 mute pressed: got {steps} steps net, {mutes} mute");
                        Line($"Windows' own volume: {level0:0.000}{(muted0 ? " muted" : "")} before, {level1:0.000}{(muted1 ? " muted" : "")} after");
                        k.Hold(false);
                        Line($"keys held after letting go: {k.Held}");
                        Line(steps == 6 && mutes == 1 && Math.Abs(level0 - level1) < 0.001 && muted0 == muted1 ? "RESULT: OK" : "RESULT: FAILED");
                    }
                    break;
                }
                case "--speakers-serve": // --speakers-serve seconds log.txt: stream over HTTP and fetch it here
                {
                    double seconds = double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                    using var session = new NetworkSession(new NetworkSessionOptions
                    {
                        Clock = () => LoopbackFeed.Now,
                        AacEncoderFactory = MfAacEncoder.IsAvailable() ? () => new MfAacEncoder() : null,
                        Identity = PairingIdentity.Create(),
                        HttpPort = 8765,
                        HttpBind = System.Net.IPAddress.Loopback, // a test: no firewall prompt
                        Log = Line,
                    });
                    using var feed = new LoopbackFeed(session.Write, Line);
                    feed.Start();
                    session.SetSong(new NowPlaying("Test song", "Test artist", "Test album", 200, 10, LoopbackFeed.Now, true, [0xFF, 0xD8, 0xFF, 0xD9]));
                    int port = session.HttpPort;
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(seconds + 10) };
                    foreach (string path in new[] { $"/{session.Key}/stream.wav", $"/{session.Key}/stream.aac" })
                    {
                        if (path.EndsWith(".aac") && !session.CanEncodeAac) { Line("no AAC encoder"); continue; }
                        using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}{path}");
                        using var resp = http.Send(req, HttpCompletionOption.ResponseHeadersRead);
                        using var body = resp.Content.ReadAsStream();
                        var buf = new byte[65536];
                        long total = 0;
                        var sw = Stopwatch.StartNew();
                        double firstAt = double.NaN;
                        while (sw.Elapsed.TotalSeconds < seconds)
                        {
                            int n = body.Read(buf, 0, buf.Length);
                            if (n <= 0) break;
                            if (double.IsNaN(firstAt)) firstAt = sw.Elapsed.TotalSeconds;
                            total += n;
                        }
                        double span = sw.Elapsed.TotalSeconds - firstAt;
                        Line($"{path}: {(int)resp.StatusCode} {resp.Content.Headers.ContentType}, first bytes after {firstAt * 1000:0} ms, {total} bytes, {total * 8 / 1000.0 / span:0} kbit/s over {span:0.0} s");
                    }
                    var art = http.GetByteArrayAsync($"http://127.0.0.1:{port}/{session.Key}/artwork.jpg").GetAwaiter().GetResult();
                    Line($"/artwork.jpg: {art.Length} bytes");
                    break;
                }
                case "--speakers-volume": // --speakers-volume description-url out.txt: what a UPnP speaker says of itself. Changes nothing.
                {
                    var r = Ssdp.Describe(a[1]) ?? throw new IOException("no description there");
                    Line($"{r.Name} ({r.Manufacturer} {r.Model}), {r.Host}");
                    Line($"volume: {Upnp.GetVolume(r)?.ToString() ?? "can't say"}");
                    var (state, uri) = Upnp.Playing(r);
                    Line($"state: {state}, playing: {(uri.Length > 80 ? uri[..80] + "…" : uri)}");
                    Line($"title: {Upnp.NowPlaying(r) ?? "nothing"}");
                    break;
                }
                case "--speakers-remote": // --speakers-remote speaker-ip out.txt: is the AirPlay remote control found on the speaker's
                {                         // network at the right address, and does it refuse everyone but the speaker? Nothing plays.
                    string id = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
                    using var remote = new RemoteControl(id, (_, _) => null, (_, _, _) => { }, Line);
                    string local = LocalNetwork.LocalAddressFor(a[1]);
                    remote.Announce(System.Net.IPAddress.Parse(local));
                    Line($"remote control on port {remote.Port}, announced as iTunes_Ctrl_{id} at {local} for {a[1]}");
                    Thread.Sleep(2500);
                    var heard = new SortedSet<string>();
                    var found = Mdns.Browse(["_dacp._tcp.local"], TimeSpan.FromSeconds(4), onAddress: m => heard.Add(m)).Where(m => m.Instance.EndsWith(id)).ToList();
                    foreach (string h in heard) Line("heard: " + h);
                    Line("a speaker there gets: " + (heard.FirstOrDefault(h => h.EndsWith($"(said by {local})")) ?? "no address"));
                    Line(found.Count == 0 ? "not found on the network" : "found: " + string.Join(", ", found.Select(f => $"{f.Instance} at {f.Host}:{f.Port}")));
                    using var http = new HttpClient();
                    using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{remote.Port}/ctrl-int/1/volumeup");
                    req.Headers.TryAddWithoutValidation("Active-Remote", "12345");
                    using var resp = http.Send(req);
                    Line($"a stranger's volumeup: {(int)resp.StatusCode}");
                    break;
                }
                case "--speakers-cast-status": // --speakers-cast-status host[:port] [seconds] out.txt: asks a Chromecast what it's
                {                              // doing (volume, running app), then listens to what it says for a while. Plays nothing.
                    var (host, port) = CastAddress(a[1]);
                    double listen = a.Length > 3 ? double.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture) : 0;
                    var c = new CastClient(host, port, Line) { Verbose = true };
                    var sw = Stopwatch.StartNew();
                    c.Connect();
                    Line($"connected to {host}:{port} with TLS in {sw.ElapsedMilliseconds} ms");
                    var status = c.GetStatus(TimeSpan.FromSeconds(5));
                    Line(status == null ? "no status within 5 s" : "status: " + status.ToJsonString());
                    // A media player running there: what it plays, and whether it really plays (read-only too)
                    foreach (var app in (status?["applications"] as System.Text.Json.Nodes.JsonArray ?? []).OfType<System.Text.Json.Nodes.JsonObject>())
                    {
                        bool media = (app["namespaces"] as System.Text.Json.Nodes.JsonArray ?? []).Any(n => n?["name"]?.GetValue<string>() == "urn:x-cast:com.google.cast.media");
                        if (!media || app["transportId"]?.GetValue<string>() is not { } tid) continue;
                        var m = c.GetMediaStatus(tid, TimeSpan.FromSeconds(15));
                        Line($"{app["displayName"]}: " + (m == null ? "no media status within 15 s" : m.ToJsonString()));
                    }
                    if (listen > 0)
                    {
                        Line($"listening for {listen:0} s");
                        Thread.Sleep(TimeSpan.FromSeconds(listen));
                    }
                    c.Close();
                    break;
                }
                case "--speakers-cast-play": // --speakers-cast-play host[:port] seconds out.txt: plays this PC's sound on one
                {                            // Chromecast for a while, at the volume it already has. Audible: a real test.
                    var (host, port) = CastAddress(a[1]);
                    double seconds = double.Parse(a[2], System.Globalization.CultureInfo.InvariantCulture);
                    int volume;
                    {
                        var probe = new CastClient(host, port);
                        probe.Connect();
                        var level = probe.GetStatus(TimeSpan.FromSeconds(5))?["volume"]?["level"]?.GetValue<double>();
                        probe.Close();
                        volume = (int)Math.Round((level ?? 0.3) * 100);
                        Line($"speaker volume {volume}% (left as it is)");
                    }
                    using var session = new NetworkSession(new NetworkSessionOptions
                    {
                        Clock = () => LoopbackFeed.Now,
                        AacEncoderFactory = MfAacEncoder.IsAvailable() ? () => new MfAacEncoder() : null,
                        Identity = PairingIdentity.Create(),
                        Log = Line,
                    });
                    using var feed = new LoopbackFeed(session.Write, Line);
                    feed.Start();
                    var device = new NetDevice($"cast:{host}", host, NetProtocol.Cast, host, port, new Dictionary<string, string>());
                    var o = session.Add("cast-test", device, volume, 0);
                    o.StateChanged += x => Line($"output {x.State}{(x.Problem != null ? ": " + x.Problem : "")}");
                    Thread.Sleep(TimeSpan.FromSeconds(seconds));
                    Line($"after {seconds:0} s: {o.State}{(o.Problem != null ? ": " + o.Problem : "")}, last fetch {LoopbackFeed.Now - session.LastFetchBy(host):0.0} s ago");
                    session.Remove("cast-test");
                    Thread.Sleep(1500);
                    break;
                }
                case "--speakers-engine": // --speakers-engine seconds log.txt: the engine as the tray uses it, with only
                {                         // "listen in a browser" on, so it finds speakers but plays on none of them
                    double seconds = double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                    string dir = Path.Combine(Path.GetTempPath(), "soundbeam-selfcheck-" + Guid.NewGuid().ToString("N")[..8]);
                    Settings.FileOverride = Path.Combine(dir, "settings.json"); // left set: yours is never written
                    try
                    {
                        var s = new Settings { Name = "SoundBeam self-check" };
                        int changes = 0;
                        using (var engine = new SpeakerEngine(s))
                        {
                            engine.Changed += () => Interlocked.Increment(ref changes);
                            var sw = Stopwatch.StartNew();
                            engine.Search().Wait();
                            Line($"scan took {sw.ElapsedMilliseconds} ms");
                            foreach (var v in engine.List())
                                Line($"  {v.Name}: {v.Kind} ({string.Join(", ", v.Ways.Select(w => w.Title))}), volume {v.Volume}{(v.IsTv ? ", TV" : "")}{(v.IsPhone ? ", phone" : "")}");
                            engine.SetListen(true);
                            for (int i = 0; i < 100 && engine.ListenUrls.Count == 0; i++) Thread.Sleep(50);
                            Line($"playing {engine.Playing}, on speakers {engine.SoundOnSpeakers}, notice {engine.Notice ?? "none"}");
                            var urls = engine.ListenUrls;
                            Line("listen at " + string.Join(" and ", urls));
                            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(seconds + 10) };
                            foreach (string url in urls)
                            {
                                using var resp = http.Send(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead);
                                using var body = resp.Content.ReadAsStream();
                                var buf = new byte[65536];
                                long total = 0;
                                var t = Stopwatch.StartNew();
                                while (t.Elapsed.TotalSeconds < seconds / urls.Count)
                                {
                                    int n = body.Read(buf, 0, buf.Length);
                                    if (n <= 0) break;
                                    total += n;
                                }
                                Line($"{url}: {(int)resp.StatusCode} {resp.Content.Headers.ContentType}, {total * 8 / 1000.0 / t.Elapsed.TotalSeconds:0} kbit/s");
                            }
                            engine.Stop();
                            Line($"after stop: playing {engine.Playing}, notice {engine.Notice ?? "none"}, {changes} change events");
                        }
                        Line($"settings saved to the self-check's own file: {File.Exists(Settings.FileOverride)}");
                    }
                    finally { try { Directory.Delete(dir, true); } catch { } }
                    break;
                }
                case "--speakers-idle": // --speakers-idle seconds log.txt: everything the app runs in the tray, with settings and
                {                       // a pair code of its own, and what that costs while nothing happens
                    double seconds = double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture);
                    string dir = Path.Combine(Path.GetTempPath(), "soundbeam-selfcheck-" + Guid.NewGuid().ToString("N")[..8]);
                    Settings.FileOverride = Path.Combine(dir, "settings.json");
                    try
                    {
                        var s = new Settings { Name = "SoundBeam self-check", Auto = false };
                        using var engine = new SpeakerEngine(s);
                        using var hub = new Hub(s, new Net(s), new WindowsHeadphones());
                        hub.Attach(engine);
                        using var home = new Home(s, hub, engine);
                        using var sound = new SoundWatch();
                        using var calls = new CallWatch();
                        int told = 0;
                        sound.Changed += () => Interlocked.Increment(ref told);
                        home.Changed += _ => Interlocked.Increment(ref told);
                        Thread.Sleep(6000); // starting up doesn't count
                        var p = Process.GetCurrentProcess();
                        var cpu = p.TotalProcessorTime;
                        int before = told;
                        Thread.Sleep(TimeSpan.FromSeconds(seconds));
                        p.Refresh();
                        double used = (p.TotalProcessorTime - cpu).TotalMilliseconds;
                        Line($"idle for {seconds:0} s: {used:0} ms of processor time ({used / seconds / 10:0.000} % of one core), {told - before} changes seen, {p.WorkingSet64 / 1048576} MB, {p.Threads.Count} threads");
                        Line($"list: {string.Join(", ", home.Board.Places.Select(x => x.Name + (x.On ? "*" : "")))}");
                        Line($"playing {sound.Playing}, in a call {calls.InCall}");
                    }
                    finally { try { Directory.Delete(dir, true); } catch { } }
                    break;
                }
                default:
                    return 2;
            }
            return 0;
        }
        catch (Exception e)
        {
            Line("failed: " + e);
            return 1;
        }
        finally
        {
            lock (lines) File.WriteAllLines(outFile, lines);
        }
    }

    /// <summary>Windows' own volume on the default output (0 to 1), and whether it's muted.</summary>
    private static (float Level, bool Muted) PcLevel()
    {
        var en = (CoreAudio.IMMDeviceEnumerator)new CoreAudio.MMDeviceEnumeratorCom();
        en.GetDefaultAudioEndpoint(0, 1, out var dev);
        var ep = CoreAudio.Activate<CoreAudio.IAudioEndpointVolume>(dev);
        ep.GetMasterVolumeLevelScalar(out float level);
        ep.GetMute(out bool muted);
        return (level, muted);
    }

    /// <summary>Presses and lets go of a key, the way a keyboard does.</summary>
    private static void Press(byte key)
    {
        keybd_event(key, 0, 1, 0);
        keybd_event(key, 0, 1 | 2, 0);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scan, uint flags, nint extra);

    private static (string Host, int Port) CastAddress(string s)
    {
        int i = s.LastIndexOf(':');
        return i > 0 && int.TryParse(s[(i + 1)..], out int p) ? (s[..i], p) : (s, 8009);
    }
}
