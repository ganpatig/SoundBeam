using SoundBeam.Speakers.Audio;

namespace SoundBeam.Speakers;

/// <summary>What the picture on screen says after a press of a volume key: which speaker (or how many), and its volume now.</summary>
public sealed record KeyPicture(string Name, int Volume, bool Muted, bool IsTv);

/// <summary>
/// One volume for everything this PC plays on: the volume keys, Windows' own slider and the mute key move all of its
/// speakers together. And this PC goes quiet exactly when its speakers can be heard, not when they start to connect.
/// </summary>
public sealed partial class SpeakerEngine
{
    /// <summary>What one press of a volume key does, the same as in Windows.</summary>
    const int KeyStep = 2;

    readonly VolumeGroup together = new();
    VolumeKeys? keys;

    /// <summary>A volume key was pressed while this PC plays on speakers. Raised on the keys' own thread.</summary>
    public event Action<KeyPicture>? KeyPressed;

    /// <summary>The volume keys come to SoundBeam right now.</summary>
    public bool HasKeys => keys?.Held == true;

    /// <summary>The speakers the volume keys move (lock held).</summary>
    List<Speaker> Real() => live.Values.Where(x => !x.IsPhone && !leaving.ContainsKey(x.Id)).ToList();

    /// <summary>Average volume of the speakers playing (friends' phones excluded): what Windows' slider shows.</summary>
    int Master()
    {
        lock (gate)
        {
            var on = Real();
            return on.Count == 0 ? 50 : (int)Math.Round(on.Average(x => VolumeFor(x.Id)));
        }
    }

    void ShowMaster() => pc?.Show(Master());

    /// <summary>A volume picked here for a speaker this PC plays on, or will (lock held).</summary>
    void Set(string id, int v)
    {
        Ss.Volumes[id] = v;
        if (v > 0) beforeMute.Remove(id);
        if (!live.TryGetValue(id, out var x)) return;
        if (x.Output != null) x.Output.Volume = v;
        else x.VolumeChosen = true;
    }

    /// <summary>Volume keys: <paramref name="steps"/> up, or down when negative.</summary>
    internal void PressVolume(int steps)
    {
        Move(steps * KeyStep);
        ShowPicture();
    }

    /// <summary>The mute key.</summary>
    internal void PressMute()
    {
        ToggleMute();
        ShowPicture();
    }

    void ShowPicture()
    {
        KeyPicture p;
        lock (gate)
        {
            var on = Real();
            if (on.Count == 0) return;
            int v = Master();
            p = new KeyPicture(on.Count == 1 ? NameFor(on[0].Id) : $"{on.Count} speakers", v, v == 0,
                on.Count == 1 && groups.FirstOrDefault(g => g.Id == on[0].Id)?.IsTv == true);
        }
        KeyPressed?.Invoke(p);
    }

    /// <summary>Windows' slider: the speakers' average becomes <paramref name="target"/>.</summary>
    void SetMaster(int target) => Move(target - Master());

    /// <summary>Moves every speaker this PC plays on by the same amount, keeping their balance.</summary>
    void Move(int by)
    {
        if (by == 0) return;
        lock (gate)
        {
            var on = Real();
            if (on.Count == 0) return;
            // Turning up while everything is muted: back to where the speakers were, a step louder
            if (by > 0 && beforeMute.Count > 0 && on.All(x => VolumeFor(x.Id) == 0))
                foreach (var x in on) if (beforeMute.TryGetValue(x.Id, out int was)) Ss.Volumes[x.Id] = was;
            foreach (var (id, v) in together.Move(on.ToDictionary(x => x.Id, x => VolumeFor(x.Id)), by, Now)) Set(id, v);
        }
        SaveSoon();
        ShowMaster();
        Raise();
    }

    /// <summary>The mute key: mutes every speaker this PC plays on, or brings them back.</summary>
    void ToggleMute()
    {
        List<string> ids;
        lock (gate) ids = Real().Select(x => x.Id).ToList();
        ToggleMute(ids);
    }

    void ToggleMute(IReadOnlyList<string> ids)
    {
        lock (gate)
        {
            bool mute = ids.Any(id => VolumeFor(id) > 0);
            foreach (string id in ids)
            {
                int v = VolumeFor(id);
                if (!mute) Set(id, beforeMute.GetValueOrDefault(id, 20));
                else if (v > 0)
                {
                    Set(id, 0);
                    beforeMute[id] = v;
                }
            }
        }
        SaveSoon();
        ShowMaster();
        Raise();
    }

    // ------------------------------------------------------------------------------------------ this PC's own sound

    /// <summary>This PC is silent, and its volume keys move the speakers.</summary>
    internal bool Quiet { get; private set; }

    /// <summary>
    /// Makes this PC quiet while its sound can be heard from speakers, and takes the volume keys for them. Not before: a
    /// speaker needs a moment to connect and to fill its buffer, and until then the sound goes on here. Not for a
    /// friend's phone either: then both listen.
    /// </summary>
    void UpdateQuiet()
    {
        PcVolume? p;
        string? output;
        bool quiet;
        double wait = 0;
        lock (gate)
        {
            p = pc;
            output = feed?.OutputId;
            double now = Now;
            LetGoOfReplaced();
            var up = live.Values.Where(x => !x.IsPhone && x.State is SpeakerState.Playing or SpeakerState.Reconnecting).ToList();
            // The next one whose buffer fills: this PC, or the speaker it replaces, goes quiet then
            foreach (var x in up) if (x.AudibleAt > now) wait = wait == 0 ? x.AudibleAt - now : Math.Min(wait, x.AudibleAt - now);
            // Also while the microphone times the speakers: this PC's own sound would drown them out.
            quiet = session != null && (pausing || up.Any(x => now >= x.AudibleAt) || syncing);
            Quiet = quiet;
        }
        if (wait > 0) _ = Task.Delay(TimeSpan.FromSeconds(wait + 0.02)).ContinueWith(_ => { UpdateQuiet(); Raise(); }, TaskScheduler.Default);
        lock (keyGate) (keys ??= new VolumeKeys(PressVolume, PressMute, Log.Write)).Hold(quiet && p != null && parts.Keys);
        if (p == null) return;
        if (quiet && output != null) p.Hold(output, Master());
        else p.Release();
    }

    /// <summary>The keys aren't taken under <see cref="gate"/>: letting go waits for a press that may need it.</summary>
    readonly object keyGate = new();
}
