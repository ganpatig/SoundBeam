using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Discovery;
using Windows.Media.Control;

namespace SoundBeam.Speakers;

/// <summary>Pairing with speakers that show a code, and pausing the music while speakers are gone.</summary>
public sealed partial class SpeakerEngine
{
    // ------------------------------------------------------------------------------------------ AirPlay pairing

    PairingIdentity Identity()
    {
        if (Ss.AirPlayId is { Length: > 0 } id && Ss.AirPlaySeed is { Length: 64 } seed)
            return new PairingIdentity(id, Convert.FromHexString(seed));
        var created = PairingIdentity.Create();
        Ss.AirPlayId = created.PairingId;
        Ss.AirPlaySeed = Convert.ToHexString(created.Seed);
        s.Save();
        return created;
    }

    PairedAccessory? LoadPairing(string deviceId)
    {
        if (!Ss.Pairings.TryGetValue(deviceId, out var v)) return null;
        var parts = v.Split('|');
        return parts.Length == 2 ? new PairedAccessory(parts[0], Convert.FromHexString(parts[1])) : null;
    }

    void SavePairing(string deviceId, PairedAccessory? a)
    {
        lock (gate)
        {
            if (a == null) Ss.Pairings.Remove(deviceId);
            else Ss.Pairings[deviceId] = $"{a.AccessoryId}|{Convert.ToHexString(a.PublicKey)}";
        }
        SaveSoon();
    }

    string? AskPin(NetDevice d)
    {
        lock (gate)
        {
            if (live.Values.Any(x => x.Device.Id == d.Id && x.State == SpeakerState.Reconnecting))
            {
                pinRefused.Add(d.Id);
                return null;
            }
        }
        Raise();
        return PinPrompt?.Invoke(NetSpeakers.CleanName(d.Name));
    }

    // ------------------------------------------------------------------------------------------ pausing the music

    readonly MusicPauser pauser;

    /// <summary>
    /// Pauses what plays on this PC while every speaker is gone, and lets it carry on when they're back soon, through
    /// Windows' media controls (the phone uses audio focus for the same).
    /// </summary>
    sealed class MusicPauser(bool real)
    {
        // Only touched by the steps, which run one after another
        readonly List<GlobalSystemMediaTransportControlsSession> paused = new();
        readonly object gate = new();
        Task chain = Task.CompletedTask;

        /// <summary>Runs after the step before it finished, so a quick pause-then-resume can't overtake itself.</summary>
        void Then(Func<Task> step)
        {
            lock (gate) chain = chain.ContinueWith(_ => step(), TaskScheduler.Default).Unwrap();
        }

        public void Pause() => Then(async () =>
        {
            if (real) try
            {
                var m = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                foreach (var x in m.GetSessions())
                {
                    if (x.GetPlaybackInfo()?.PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
                    if (!await x.TryPauseAsync()) continue;
                    paused.Add(x);
                    Log.Write($"speakers: paused {x.SourceAppUserModelId} while the speakers are gone");
                }
            }
            catch (Exception e) { Log.Write("speakers: pause: " + e.Message); }
        });

        public void Resume() => Then(async () =>
        {
            foreach (var x in paused)
                try { await x.TryPlayAsync(); } catch { } // the app closed meanwhile
            paused.Clear();
        });

        /// <summary>Lets go without restarting the music (a long drop-out, or streaming stopped meanwhile).</summary>
        public void Forget() => Then(() =>
        {
            paused.Clear();
            return Task.CompletedTask;
        });

        /// <summary>Pauses without meaning to carry on (the speaker plays for another device now). Done when it's paused.</summary>
        public Task PauseForGood()
        {
            Pause();
            Forget();
            lock (gate) return chain;
        }
    }
}

/// <summary>The phone's rules for the music while speakers are gone.</summary>
internal sealed class MusicHold
{
    public const double PauseAfter = 1, ResumeWithin = 30, GiveUp = 300;

    public enum Action { None, Pause, Resume, KeepPaused, Back, Stop }

    double allDownSince = double.NaN, pausedAt = double.NaN;
    bool kept, stopped;

    public void Reset()
    {
        allDownSince = pausedAt = double.NaN;
        kept = stopped = false;
    }

    public Action Update(double now, int speakers, int down)
    {
        if (stopped) return Action.None;
        if (speakers == 0 || down < speakers)
        {
            allDownSince = double.NaN;
            if (!double.IsNaN(pausedAt))
            {
                pausedAt = double.NaN;
                return Action.Resume;
            }
            if (kept)
            {
                kept = false;
                return speakers > 0 ? Action.Back : Action.None;
            }
            return Action.None;
        }
        if (double.IsNaN(allDownSince)) allDownSince = now;
        double gone = now - allDownSince;
        if (gone >= GiveUp)
        {
            stopped = true;
            return Action.Stop;
        }
        if (double.IsNaN(pausedAt) && !kept && gone >= PauseAfter)
        {
            pausedAt = now;
            return Action.Pause;
        }
        if (!double.IsNaN(pausedAt) && now - pausedAt >= ResumeWithin)
        {
            pausedAt = double.NaN;
            kept = true;
            return Action.KeepPaused;
        }
        return Action.None;
    }
}
