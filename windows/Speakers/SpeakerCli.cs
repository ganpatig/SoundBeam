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
                    foreach (string path in new[] { "/stream.wav", "/stream.aac" })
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
                    var art = http.GetByteArrayAsync($"http://127.0.0.1:{port}/artwork.jpg").GetAwaiter().GetResult();
                    Line($"/artwork.jpg: {art.Length} bytes");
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
                        s.Speakers.ListenInBrowser = true;
                        int changes = 0;
                        using (var engine = new SpeakerEngine(s))
                        {
                            engine.Changed += () => Interlocked.Increment(ref changes);
                            var sw = Stopwatch.StartNew();
                            engine.Scan().Wait();
                            Line($"scan took {sw.ElapsedMilliseconds} ms");
                            foreach (var v in engine.List())
                                Line($"  {v.Name}: {v.Kind} ({string.Join(", ", v.Ways.Select(w => w.Title))}), volume {v.Volume}{(v.IsTv ? ", TV" : "")}{(v.IsPhone ? ", phone" : "")}");
                            engine.Start().Wait();
                            Line($"playing {engine.Playing}, on speakers {engine.SoundOnSpeakers}, status {engine.Status ?? "none"}");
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
                            Line($"after stop: playing {engine.Playing}, status {engine.Status ?? "none"}, {changes} change events");
                        }
                        Line($"settings saved to the self-check's own file: {File.Exists(Settings.FileOverride)}");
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
            File.WriteAllLines(outFile, lines);
        }
    }
}
