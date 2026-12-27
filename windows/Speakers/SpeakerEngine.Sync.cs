using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Streaming;
using SoundBeam.Speakers.Sync;

namespace SoundBeam.Speakers;

/// <summary>Lining the speakers up with the microphone.</summary>
public sealed partial class SpeakerEngine
{
    /// <summary>The microphone is timing the speakers.</summary>
    public bool Syncing { get { lock (gate) return syncing; } }

    /// <summary>What the last sync did, or how the one running is getting on; null when there's nothing to say.</summary>
    public string? SyncText { get; private set; }

    /// <summary>Speakers a sync would line up: playing, and not a friend's phone (it isn't in the room).</summary>
    List<SyncTarget> SyncTargets()
    {
        lock (gate)
            return session == null ? []
                : live.Values.Where(x => !x.IsPhone && x.State == SpeakerState.Playing && x.Output != null)
                    .Select(x => new SyncTarget(this, x.Id, NameFor(x.Id))).ToList();
    }

    /// <summary>How many speakers a sync would line up now (it takes two).</summary>
    public int SyncableCount => SyncTargets().Count;

    /// <summary>Roughly how long a sync takes now, in seconds.</summary>
    public int SyncSeconds => (int)Math.Ceiling(SpeakerSync.Estimate(SyncTargets()));

    /// <summary>
    /// Lines up the playing speakers: each plays three short chirps in turn (the others get silence) and this PC's
    /// microphone times them; then every speaker but the latest is held back to meet it. Makes sound.
    /// </summary>
    public void SyncSpeakers()
    {
        CancellationTokenSource cancel;
        lock (gate)
        {
            if (syncing || session == null) return;
            syncing = true;
            cancel = syncCancel = new CancellationTokenSource();
        }
        SyncText = "Starting…";
        Raise();
        new Thread(() => RunSync(cancel.Token)) { IsBackground = true, Name = "SoundBeam speaker sync" }.Start();
    }

    public void CancelSync()
    {
        lock (gate) syncCancel?.Cancel();
    }

    void RunSync(CancellationToken cancel)
    {
        var targets = SyncTargets();
        Microphone? mic = null;
        string? done = null;
        try
        {
            if (targets.Count < 2)
            {
                SyncText = "Play on two or more speakers to line them up.";
                return;
            }
            mic = Microphone.Start(Log.Write);
            UpdateQuiet();
            test.Active = true;
            var clock = new RealClock();
            // The silence reaches every speaker (the music they still had queued plays out), the microphone settles.
            clock.Wait(SpeakerSync.SettleSeconds(targets), cancel);
            Log.Write($"speakers: syncing {string.Join(", ", targets.Select(t => t.Name))}");
            var readings = SpeakerSync.Measure(targets, test, mic.Recording, clock, i =>
            {
                SyncText = $"Listening to {targets[i].Name}… ({i + 1} of {targets.Count})";
                Raise();
            }, cancel);
            foreach (var r in readings)
                Log.Write($"speakers: sync: {NameFor(r.Id)}: " + (r.Heard
                    ? $"heard {r.Seconds * 1000:0} ms after it left this PC, {r.Late * 1000:0} ms after it was due (clarity {r.Snr:0})"
                    : $"{r.Problem} (clarity {r.Snr:0})"));
            if (mic.Recording.Peak == 0) throw new MicrophoneException(MicrophoneException.Blocked);

            var heard = readings.Where(r => r.Heard).ToList();
            var missed = readings.Where(r => !r.Heard).Select(r => NameFor(r.Id)).ToList();
            if (heard.Count < 2)
            {
                SyncText = missed.Count > 0
                    ? $"Couldn't hear {And(missed)}. Turn {(missed.Count == 1 ? "it" : "them")} up or bring this PC closer, then try again."
                    : "Couldn't hear enough speakers to line them up.";
                return;
            }
            var delays = SyncPlanner.Plan(heard.ToDictionary(r => r.Id, r => r.Seconds), targets.ToDictionary(t => t.Id, t => t.DelayMs));
            foreach (var (id, ms) in delays) SetDelay(id, ms);
            done = SyncSummary(delays.Select(d => (NameFor(d.Key), d.Value)).ToList(), missed);
            Log.Write("speakers: sync: delays " + string.Join(", ", delays.Select(d => $"{NameFor(d.Key)} {d.Value} ms")));
            // The new delays take hold while the speakers still get silence.
            clock.Wait(1.5, cancel);
            SyncText = done;
        }
        catch (OperationCanceledException)
        {
            SyncText = !Playing ? null : done ?? "Sync stopped. The delays are as they were.";
        }
        catch (MicrophoneException e)
        {
            SyncText = e.Message;
        }
        catch (Exception e)
        {
            SyncText = "Sync stopped: " + e.Message;
            Log.Write("speakers: sync: " + e);
        }
        finally
        {
            test.Active = false;
            foreach (var t in targets)
            {
                t.Muted = false;
                t.Loud = false;
            }
            mic?.Dispose();
            lock (gate)
            {
                syncing = false;
                syncCancel = null;
            }
            UpdateQuiet();
            Raise();
        }
    }

    /// <summary>What a sync did, in a sentence or two.</summary>
    internal static string SyncSummary(IReadOnlyList<(string Name, int DelayMs)> delays, IReadOnlyList<string> missed)
    {
        var held = delays.Where(d => d.DelayMs > 0).Select(d => $"{d.Name} ({d.DelayMs / 1000.0:0.00} s)").ToList();
        string latest = And(delays.Where(d => d.DelayMs == 0).Select(d => d.Name).ToList());
        string text = held.Count == 0
            ? $"Lined up: {And(delays.Select(d => d.Name).ToList())} already play together."
            : $"Lined up: {And(held)} {(held.Count == 1 ? "is" : "are")} held back to meet {latest}, the latest.";
        if (missed.Count > 0) text += $" Couldn't hear {And(missed)}, so {(missed.Count == 1 ? "its delay is" : "their delays are")} unchanged.";
        return text;
    }

    static string And(IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

    /// <summary>A playing speaker as the sync sees it. Looks its output up each time, in case it reconnected meanwhile.</summary>
    sealed class SyncTarget(SpeakerEngine e, string id, string name) : ISyncTarget
    {
        public string Id => id;
        public string Name => name;

        NetOutput? Output { get { lock (e.gate) return e.live.GetValueOrDefault(id)?.Output; } }

        public double DelaySeconds => Output?.DelaySeconds ?? 0;
        public int DelayMs { get { lock (e.gate) return e.DelayMsFor(id); } }

        // AirPlay speakers play at the time they're given; a speaker fed a stream may buffer seconds of it.
        public double MaxLateSeconds => Output is AirPlayOutput ? 3 : 7;

        public bool Muted { set { if (Output is { } o) o.Muted = value; } }

        public bool Loud
        {
            set
            {
                if (Output is not { } o) return;
                int v;
                lock (e.gate) v = e.VolumeFor(id);
                o.Volume = value ? Math.Max(v, SpeakerSync.MinVolume) : v;
                if (value) o.ApplyVolumeNow();
            }
        }
    }
}
