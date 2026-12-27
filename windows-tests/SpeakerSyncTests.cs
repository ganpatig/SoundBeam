using SoundBeam.Speakers;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;
using SoundBeam.Speakers.Sync;
using Xunit.Abstractions;

namespace SoundBeam.Tests;

/// <summary>Lining speakers up with the microphone, in a made-up room: nothing here makes a sound or opens a microphone.</summary>
public class SpeakerSyncTests(ITestOutputHelper output)
{
    // ---- Finding the test sound in a recording (SoundSplit's detector)

    static float[] Record(int rate, double seconds, double arrival, float level, float noise, int seed,
        (double delay, float gain)[]? echoes = null)
    {
        var rng = new Random(seed);
        var rec = new float[(int)(rate * seconds)];
        for (int i = 0; i < rec.Length; i++)
        {
            double g = rng.NextDouble() + rng.NextDouble() + rng.NextDouble() + rng.NextDouble() - 2;
            rec[i] = (float)(g * noise);
        }
        var pattern = SyncSignal.Pattern(rate, level);
        void Mix(double at, float gain)
        {
            int start = (int)Math.Round(at * rate);
            for (int i = 0; i < pattern.Length && start + i < rec.Length; i++) rec[start + i] += pattern[i] * gain;
        }
        Mix(arrival, 1);
        foreach (var (d, g) in echoes ?? []) Mix(arrival + d, g);
        return rec;
    }

    [Theory]
    [InlineData(48000, 0.0421)]
    [InlineData(44100, 0.5127)]
    [InlineData(16000, 0.1904)]
    public void FindsTheChirpsInNoise(int rate, double arrival)
    {
        // The chirps are well below the noise: the matched filter still pulls them out.
        var rec = Record(rate, 2.6, arrival, level: 0.02f, noise: 0.05f, seed: 7);
        var d = ChirpDetector.Find(rec, rate);
        output.WriteLine($"clarity {d.Snr:F1}, at {d.Frame / (double)rate * 1000:F2} ms (true {arrival * 1000:F2})");
        Assert.True(d.Found);
        Assert.InRange(d.Frame / (double)rate, arrival - 0.0003, arrival + 0.0003);
    }

    [Fact]
    public void FollowsTheDirectSoundNotALouderEcho()
    {
        var rec = Record(48000, 2.6, 0.2, 0.05f, 0.01f, 3, echoes: [(0.0085, 1.4f), (0.021, 0.7f)]);
        var d = ChirpDetector.Find(rec, 48000);
        Assert.True(d.Found);
        Assert.InRange(d.Frame / 48000.0, 0.1997, 0.2003);
    }

    [Fact]
    public void HearsNothingInNoiseOrMusicAlone()
    {
        Assert.False(ChirpDetector.Find(Record(48000, 2.6, 0.3, level: 0f, noise: 0.05f, seed: 11), 48000).Found);
        var music = new float[48000 * 3];
        for (int i = 0; i < music.Length; i++)
        {
            double t = i / 48000.0;
            music[i] = (float)(0.3 * Math.Sin(2 * Math.PI * 880 * t) + 0.2 * Math.Sin(2 * Math.PI * 2637 * t)
                + 0.2 * Math.Sin(2 * Math.PI * (1200 + 300 * Math.Sin(2 * Math.PI * 3 * t)) * t));
        }
        Assert.False(ChirpDetector.Find(music, 48000).Found);
    }

    // ---- Turning timings into delays

    [Fact]
    public void TheLatestSpeakerGetsNoDelayAndTheOthersMeetIt()
    {
        var plan = SyncPlanner.Plan(new Dictionary<string, double> { ["move"] = 0.580, ["tv"] = 0.960, ["kitchen"] = 2.100 },
            new Dictionary<string, int> { ["tv"] = 250 });
        // Without its 250 ms the TV would be heard at 0.710 s
        Assert.Equal(1520, plan["move"]);
        Assert.Equal(1390, plan["tv"]);
        Assert.Equal(0, plan["kitchen"]);
    }

    [Fact]
    public void ADelayThatWasTooLongComesDown()
    {
        // The Move 2 was held back 2 s by hand, so it's now heard after the TV: the TV becomes the one held back.
        var plan = SyncPlanner.Plan(new Dictionary<string, double> { ["move"] = 2.580, ["tv"] = 0.710 },
            new Dictionary<string, int> { ["move"] = 2000 });
        Assert.Equal(130, plan["move"]);
        Assert.Equal(0, plan["tv"]);
    }

    // ---- The test sound takes the music's place

    [Fact]
    public void TheTestSoundReplacesTheMusicOnlyWhileActive()
    {
        var test = new TestSound();
        var music = new PcmBlock(Enumerable.Repeat((short)1000, 441 * 2).ToArray(), 5.0);
        Assert.Same(music, test.Process(music));

        test.Active = true;
        Assert.All(test.Process(music).Pcm, v => Assert.Equal(0, v));
        Assert.True(double.IsNaN(test.StartedAt));

        float[] pattern = SyncSignal.Pattern(44100, SpeakerSync.Amplitude);
        test.Play(pattern);
        var heard = new List<short>();
        double t = 6.0;
        for (int i = 0; i < 100; i++, t += 0.01)
        {
            var b = test.Process(new PcmBlock(music.Pcm, t));
            Assert.Equal(b.Time, t);
            for (int f = 0; f < b.Frames; f++)
            {
                Assert.Equal(b.Pcm[2 * f], b.Pcm[2 * f + 1]);
                heard.Add(b.Pcm[2 * f]);
            }
        }
        // It starts with the first block after Play and goes out once, then silence again
        Assert.Equal(6.0, test.StartedAt);
        for (int i = 0; i < pattern.Length; i++) Assert.InRange(heard[i], pattern[i] * 32767 - 1, pattern[i] * 32767 + 1);
        Assert.All(heard.Skip(pattern.Length), v => Assert.Equal(0, v));

        test.Active = false;
        Assert.Same(music, test.Process(music));
    }

    // ---- The microphone's recording keeps frames and time in step

    [Fact]
    public void AGapInTheRecordingIsFilledWithSilence()
    {
        var mic = new MicRecording(48000);
        mic.Add(Enumerable.Repeat(0.1f, 480).ToArray(), 10.00);
        mic.Add(Enumerable.Repeat(0.1f, 480).ToArray(), 10.01);
        // 30 ms missing (a glitch), then on
        mic.Add(Enumerable.Repeat(0.2f, 480).ToArray(), 10.05);
        Assert.Equal(480 * 2 + 1440 + 480, mic.Count);
        Assert.Equal(480 * 2 + 1440, mic.FrameAt(10.05));
        Assert.Equal(0.2f, mic.Slice(mic.FrameAt(10.05), mic.FrameAt(10.05) + 1)[0]);
        Assert.Equal(0f, mic.Slice(1000, 1001)[0]);
        Assert.Equal(10.05, mic.TimeOf(mic.FrameAt(10.05)), 4);
        Assert.Equal(0, mic.FrameAt(9));
    }

    // ---- A speaker fed a stream: a delay change moves its timing

    [Fact]
    public void MoreDelayIsSentAsSilenceAndLessLeavesAudioOut()
    {
        var d = new StreamDelay();
        Assert.Equal(0, d.Follow(0.5, 44100));      // the delay it starts with is just how it starts
        Assert.Equal(0, d.Follow(0.5, 44100));
        Assert.Equal(4410, d.Follow(0.6, 44100));   // 100 ms more: 100 ms of silence
        Assert.Equal(0, d.Skip(441));
        Assert.Equal(0, d.Follow(0.45, 44100));     // 150 ms less: that much audio left out, over the next blocks
        Assert.Equal(441, d.Skip(441));
        Assert.Equal(6615 - 441, d.Skip(100_000));
        Assert.Equal(0, d.Skip(441));
        // Less then more before the audio was left out: they cancel
        var e = new StreamDelay();
        e.Follow(1.0, 50);
        Assert.Equal(0, e.Follow(0.9, 50));         // 5 frames of 20 ms to leave out
        Assert.Equal(2, e.Follow(1.04, 50));        // 7 more: 5 cancel, 2 of silence
        Assert.Equal(0, e.Skip(1));
    }

    // ---- The whole thing, in a made-up room

    /// <summary>
    /// A room with speakers that each add their own lateness (buffering, processing, the way to the microphone), fed
    /// as the app feeds them: the test sound replaces the music, and each speaker plays what it got DelaySeconds after
    /// capture plus its own lateness. The microphone hears them all, plus noise and an echo.
    /// </summary>
    sealed class Room : ISyncClock
    {
        const double Step = 0.01;
        public readonly MicRecording Mic = new(48000);
        readonly TestSound test;
        readonly List<Speaker> speakers;
        readonly Random rng = new(3);
        readonly double start = 100;
        long steps;

        public Room(TestSound test, List<Speaker> speakers)
        {
            this.test = test;
            this.speakers = speakers;
            foreach (var s in speakers) s.Start = start;
        }

        public double Now => start + steps * Step;

        public void Wait(double seconds, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            double until = Now + seconds;
            while (Now < until - 1e-9) Tick();
        }

        void Tick()
        {
            double now = Now;
            // This PC plays a tone: what the speakers would get without the test sound
            var pcm = new short[441 * 2];
            for (int i = 0; i < 441; i++) pcm[2 * i] = pcm[2 * i + 1] = (short)(6000 * Math.Sin(2 * Math.PI * 440 * (now + i / 44100.0)));
            var block = test.Process(new PcmBlock(pcm, now));
            foreach (var s in speakers) s.Take(block);
            var mono = new float[480];
            for (int j = 0; j < 480; j++)
            {
                double tau = now + j / 48000.0, v = (rng.NextDouble() - 0.5) * 0.02;
                foreach (var s in speakers) v += s.HeardAt(tau);
                mono[j] = (float)v;
            }
            Mic.Add(mono, now);
            steps++;
        }
    }

    sealed class Speaker(string id, double minDelay, int delayMs, double late, double maxLate, float gain) : ISyncTarget
    {
        readonly List<float[]> got = [];
        public double Start;
        public int Ms = delayMs;
        public bool IsMuted, IsLoud;

        public string Id => id;
        public string Name => id;
        public double DelaySeconds => minDelay + Ms / 1000.0;
        public int DelayMs => Ms;
        public double MaxLateSeconds => maxLate;
        public bool Muted { set => IsMuted = value; }
        public bool Loud { set => IsLoud = value; }

        /// <summary>What it's sent (silence while muted), one 10 ms block after another.</summary>
        public void Take(PcmBlock b)
        {
            var mono = new float[b.Frames];
            if (!IsMuted) for (int i = 0; i < mono.Length; i++) mono[i] = (b.Pcm[2 * i] + b.Pcm[2 * i + 1]) / 65536f;
            got.Add(mono);
        }

        /// <summary>What the microphone gets from it at <paramref name="tau"/>: the sound captured DelaySeconds plus its own lateness
        /// before, and a reflection off a wall 9 ms after.</summary>
        public double HeardAt(double tau) => gain * (At(tau - DelaySeconds - late) + 0.9 * At(tau - DelaySeconds - late - 0.009));

        double At(double captured)
        {
            int k = (int)Math.Floor((captured - Start) / 0.01 + 1e-9);
            if (k < 0 || k >= got.Count) return 0;
            int f = (int)Math.Round((captured - Start - k * 0.01) * 44100);
            return f >= 0 && f < got[k].Length ? got[k][f] : 0;
        }
    }

    [Fact]
    public void LinesUpAirPlaySpeakersAndAStreamedOne()
    {
        // Move 2 and the TV over AirPlay (0.5 s buffer; the TV was held back 250 ms by hand); a Chromecast-like speaker
        // that buffers almost 2 s of its stream.
        var move = new Speaker("Move 2", 0.5, 0, late: 0.080, maxLate: 3, gain: 0.30f);
        var tv = new Speaker("TV", 0.5, 250, late: 0.210, maxLate: 3, gain: 0.20f);
        var cast = new Speaker("Kitchen", 0.0, 0, late: 1.900, maxLate: 7, gain: 0.15f);
        var all = new List<Speaker> { move, tv, cast };
        var test = new TestSound { Active = true };
        var room = new Room(test, all);
        room.Wait(1.0, default);

        var started = new List<int>();
        var readings = SpeakerSync.Measure(all, test, room.Mic, room, started.Add, default);
        foreach (var r in readings) output.WriteLine($"{r.Id}: {r.Seconds * 1000:F1} ms, {r.Late * 1000:F1} ms late, clarity {r.Snr:F0}");
        Assert.Equal([0, 1, 2], started);
        Assert.All(readings, r => Assert.True(r.Heard));
        Assert.All(all, s => Assert.False(s.IsMuted));
        Assert.All(all, s => Assert.False(s.IsLoud));

        var plan = SyncPlanner.Plan(readings.ToDictionary(r => r.Id, r => r.Seconds), all.ToDictionary(s => s.Id, s => s.Ms));
        output.WriteLine(string.Join(", ", plan.Select(p => $"{p.Key} {p.Value} ms")));
        // Each would be heard at its kind's delay plus its own lateness: 0.58, 0.71 and 1.90 s
        Assert.InRange(plan["Move 2"], 1318, 1322);
        Assert.InRange(plan["TV"], 1188, 1192);
        Assert.Equal(0, plan["Kitchen"]);

        // With the new delays all three are heard together
        foreach (var s in all) s.Ms = plan[s.Id];
        var after = SpeakerSync.Measure(all, test, room.Mic, room, null, default);
        foreach (var r in after) output.WriteLine($"after: {r.Id}: {r.Seconds * 1000:F1} ms");
        Assert.All(after, r => Assert.InRange(r.Seconds, after[2].Seconds - 0.002, after[2].Seconds + 0.002));
    }

    [Fact]
    public void ASpeakerTheMicrophoneCantHearIsLeftOut()
    {
        var move = new Speaker("Move 2", 0.5, 0, late: 0.080, maxLate: 3, gain: 0.30f);
        var far = new Speaker("Garden", 0.5, 300, late: 0.150, maxLate: 3, gain: 0f);
        var tv = new Speaker("TV", 0.5, 0, late: 0.210, maxLate: 3, gain: 0.20f);
        var all = new List<Speaker> { move, far, tv };
        var test = new TestSound { Active = true };
        var room = new Room(test, all);
        room.Wait(1.0, default);
        var readings = SpeakerSync.Measure(all, test, room.Mic, room, null, default);
        Assert.True(readings[0].Heard);
        Assert.False(readings[1].Heard);
        Assert.True(readings[2].Heard);
        var plan = SyncPlanner.Plan(readings.Where(r => r.Heard).ToDictionary(r => r.Id, r => r.Seconds), all.ToDictionary(s => s.Id, s => s.Ms));
        Assert.False(plan.ContainsKey("Garden"));
        Assert.InRange(plan["Move 2"], 128, 132);
        Assert.Equal(0, plan["TV"]);
        Assert.Equal("Lined up: Move 2 (0.13 s) is held back to meet TV, the latest. Couldn't hear Garden, so its delay is unchanged.",
            SpeakerEngine.SyncSummary([("Move 2", 130), ("TV", 0)], ["Garden"]));
    }

    [Fact]
    public void StoppingASyncUnmutesEverySpeaker()
    {
        var a = new Speaker("A", 0.5, 0, 0.05, 3, 0.3f);
        var b = new Speaker("B", 0.5, 0, 0.05, 3, 0.3f);
        var test = new TestSound { Active = true };
        var room = new Room(test, [a, b]);
        using var cancel = new CancellationTokenSource();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            SpeakerSync.Measure([a, b], test, room.Mic, room, i => { if (i == 1) cancel.Cancel(); }, cancel.Token));
        Assert.False(a.IsMuted);
        Assert.False(b.IsMuted);
        Assert.False(a.IsLoud);
    }

    // ---- How the row says a speaker plays

    [Fact]
    public void ASonosOnAirPlay1IsShownAsAirPlay()
    {
        const string features = "0x445F8A00,0x801C340";
        var sonos = new List<MdnsService>
        {
            new("_airplay._tcp.local", "Move 2", "192.168.1.62", 7000, new Dictionary<string, string>
            {
                ["deviceid"] = "02:AB:5C:11:22:33", ["features"] = features, ["model"] = "Move 2", ["manufacturer"] = "Sonos",
            }),
            new("_raop._tcp.local", "02AB5C112233@Move 2", "192.168.1.62", 7000, new Dictionary<string, string> { ["ft"] = features }),
        };
        var tv = new List<MdnsService>
        {
            new("_airplay._tcp.local", "Living Room TV", "192.168.1.105", 7000, new Dictionary<string, string>
            {
                ["deviceid"] = "02:AB:5C:77:88:99", ["features"] = features, ["model"] = "OLED65C8PUA", ["manufacturer"] = "LG Electronics",
            }),
            new("_raop._tcp.local", "02AB5C778899@Living Room TV", "192.168.1.105", 7000, new Dictionary<string, string> { ["ft"] = features }),
        };
        Assert.Equal("AirPlay", SpeakerEngine.KindOf(Assert.Single(NetworkDiscovery.AirPlay(sonos)), null));
        Assert.Equal("AirPlay 2", SpeakerEngine.KindOf(Assert.Single(NetworkDiscovery.AirPlay(tv)), null));
    }
}
