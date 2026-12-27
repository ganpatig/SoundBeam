using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers.Sync;

/// <summary>
/// Stands in for this PC's sound while speakers are being timed: silence, and the test pattern when asked. It sits
/// between the capture and the speakers, so it changes only what the speakers get, never what this PC plays.
/// </summary>
public sealed class TestSound
{
    readonly object gate = new();
    bool active;
    short[]? pattern;
    int pos;
    double startedAt = double.NaN;

    /// <summary>Whether the speakers get the test sound (silence between patterns) instead of this PC's sound.</summary>
    public bool Active
    {
        get { lock (gate) return active; }
        set
        {
            lock (gate)
            {
                active = value;
                if (!value) pattern = null;
            }
        }
    }

    /// <summary>Plays <paramref name="mono"/> (44.1 kHz, -1…1) from the start of the next block of sound.</summary>
    public void Play(float[] mono)
    {
        var p = new short[mono.Length];
        for (int i = 0; i < p.Length; i++) p[i] = (short)Math.Round(Math.Clamp(mono[i], -1f, 1f) * 32767f);
        lock (gate)
        {
            pattern = p;
            pos = 0;
            startedAt = double.NaN;
        }
    }

    /// <summary>When the pattern's first frame was captured (the time speakers schedule it by); NaN until it went out.</summary>
    public double StartedAt { get { lock (gate) return startedAt; } }

    /// <summary>What the speakers get instead of <paramref name="block"/> (the block itself while not active).</summary>
    public PcmBlock Process(PcmBlock block)
    {
        lock (gate)
        {
            if (!active) return block;
            var pcm = new short[block.Pcm.Length];
            if (pattern != null)
            {
                if (pos == 0) startedAt = block.Time;
                for (int i = 0; i < block.Frames && pos < pattern.Length; i++, pos++) pcm[2 * i] = pcm[2 * i + 1] = pattern[pos];
                if (pos >= pattern.Length) pattern = null;
            }
            return new PcmBlock(pcm, block.Time);
        }
    }
}

/// <summary>A playing speaker, as the sync sees it.</summary>
public interface ISyncTarget
{
    string Id { get; }
    string Name { get; }

    /// <summary>Seconds behind capture it's fed now: what its kind of connection needs plus its own delay setting.</summary>
    double DelaySeconds { get; }

    /// <summary>Its own delay setting (ms).</summary>
    int DelayMs { get; }

    /// <summary>How long after it's due its sound may still come and be counted (speakers that buffer a stream take seconds).</summary>
    double MaxLateSeconds { get; }

    /// <summary>Sends silence instead of the test sound (while another speaker is timed).</summary>
    bool Muted { set; }

    /// <summary>Turns it up to at least a third while it's timed, so the microphone hears it; false puts its volume back.</summary>
    bool Loud { set; }
}

/// <summary>The clock and the waiting (real time in the app, made-up time in the tests).</summary>
public interface ISyncClock
{
    double Now { get; }

    /// <summary>Waits <paramref name="seconds"/>; throws <see cref="OperationCanceledException"/> when cancelled.</summary>
    void Wait(double seconds, CancellationToken cancel);
}

/// <summary>Real time, on the clock speakers are fed on.</summary>
public sealed class RealClock : ISyncClock
{
    public double Now => LoopbackFeed.Now;

    public void Wait(double seconds, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (seconds > 0 && cancel.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds))) throw new OperationCanceledException(cancel);
    }
}

/// <summary>What the microphone found for one speaker.</summary>
/// <param name="Seconds">From the test sound leaving this PC (its capture time) to the microphone hearing it.</param>
/// <param name="Late">How much later than it was due (its own buffering and processing, and the sound's way to the microphone).</param>
public sealed record SyncReading(string Id, bool Heard, double Seconds, double Late, double Snr, string? Problem);

/// <summary>
/// Times each playing speaker with the microphone: every other speaker gets silence, this one gets three short
/// chirps, and the microphone notes when they arrive. Every speaker is heard by the same microphone, so the
/// microphone's own delay cancels out when they're compared. As the phone and SoundSplit do it.
/// </summary>
public static class SpeakerSync
{
    public const float Amplitude = 0.35f;

    /// <summary>The volume a speaker is turned up to while it's timed (as the phone does).</summary>
    public const int MinVolume = 35;

    /// <summary>Lets the volume reach the speaker before its test sound.</summary>
    const double VolumeSettle = 0.3;

    /// <summary>How long to wait, once the speakers get silence, before timing them: until the music they had queued
    /// has played out and the microphone has settled.</summary>
    public static double SettleSeconds(IReadOnlyList<ISyncTarget> speakers) =>
        1.0 + (speakers.Count > 0 ? speakers.Max(s => s.DelaySeconds) : 0);

    /// <summary>Roughly how long timing <paramref name="speakers"/> and setting their delays takes, for the user.</summary>
    public static double Estimate(IReadOnlyList<ISyncTarget> speakers) =>
        SettleSeconds(speakers) + speakers.Sum(s => VolumeSettle + s.DelaySeconds + SyncSignal.TotalSeconds + s.MaxLateSeconds) + 1.5;

    /// <summary>
    /// Times every speaker in turn; makes sound. <paramref name="test"/> must be active (the speakers get silence) and
    /// <paramref name="mic"/> recording. Each speaker ends up unmuted, at its own volume.
    /// </summary>
    public static List<SyncReading> Measure(IReadOnlyList<ISyncTarget> speakers, TestSound test, MicRecording mic, ISyncClock clock,
        Action<int>? starting, CancellationToken cancel)
    {
        var readings = new List<SyncReading>();
        float[] pattern = SyncSignal.Pattern(LoopbackFeed.Rate, Amplitude);
        try
        {
            for (int i = 0; i < speakers.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                starting?.Invoke(i);
                ISyncTarget s = speakers[i];
                foreach (var o in speakers) o.Muted = !ReferenceEquals(o, s);
                SyncReading r;
                try
                {
                    s.Loud = true;
                    clock.Wait(VolumeSettle, cancel);
                    r = MeasureOne(s, test, pattern, mic, clock, cancel, out double started);
                    // The pattern reaches every speaker (as silence for the muted ones) before another one is unmuted.
                    double clear = started + speakers.Max(o => o.DelaySeconds) + SyncSignal.TotalSeconds + 0.3;
                    // A speaker not heard may still play it, later: let that pass before timing the next one.
                    if (!r.Heard) clear = Math.Max(clear, clock.Now + s.MaxLateSeconds);
                    if (clock.Now < clear) clock.Wait(clear - clock.Now, cancel);
                }
                finally { s.Loud = false; }
                readings.Add(r);
            }
        }
        finally
        {
            foreach (var o in speakers) o.Muted = false;
        }
        return readings;
    }

    static SyncReading MeasureOne(ISyncTarget s, TestSound test, float[] pattern, MicRecording mic, ISyncClock clock,
        CancellationToken cancel, out double started)
    {
        test.Play(pattern);
        started = double.NaN;
        for (int i = 0; i < 150 && double.IsNaN(started); i++)
        {
            clock.Wait(0.01, cancel);
            started = test.StartedAt;
        }
        if (double.IsNaN(started)) throw new InvalidOperationException("the test sound didn't go out");

        double due = started + s.DelaySeconds;
        double end = due + SyncSignal.TotalSeconds + s.MaxLateSeconds;
        if (clock.Now < end) clock.Wait(end - clock.Now, cancel);

        // From the moment it went out: a speaker that ignores the time it's given plays it early.
        int from = mic.FrameAt(started - 0.05), to = mic.FrameAt(end);
        if (to - from < mic.Rate) return new SyncReading(s.Id, false, 0, 0, 0, "The microphone didn't record anything.");
        Detection d = ChirpDetector.Find(mic.Slice(from, to), mic.Rate);
        double heard = mic.TimeOf(from + d.Frame);
        double seconds = heard - started, late = heard - due;
        if (!d.Found || double.IsNaN(heard)) return new SyncReading(s.Id, false, seconds, late, d.Snr, "couldn't hear it");
        if (seconds < 0) return new SyncReading(s.Id, false, seconds, late, d.Snr, "the timing made no sense");
        return new SyncReading(s.Id, true, seconds, late, d.Snr, null);
    }
}
