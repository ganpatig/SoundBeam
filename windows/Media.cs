using Windows.Media.Control;

namespace SoundBeam;

/// <summary>Pauses whatever is playing (music apps, browsers) through Windows' media controls.</summary>
public static class Media
{
    static GlobalSystemMediaTransportControlsSessionManager? mgr;
    // Every media session we listen to, with its handler (to unhook it when the session list changes).
    static readonly List<(GlobalSystemMediaTransportControlsSession s,
        Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> h)> watched = new();

    /// <summary>Some app (browser, Spotify, a video player) says it is playing right now. Windows pushes this, nothing is polled.</summary>
    public static volatile bool Playing;
    static bool started;
    static DateTime stoppedAt = DateTime.MinValue;
    public static event Action? PlayingChanged;
    /// <summary>An app just started playing: lets the switch start at once instead of after ~1.5 s of sound.</summary>
    public static event Action? PlaybackStarted;

    public static async Task Watch()
    {
        try
        {
            mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            mgr.SessionsChanged += (_, _) => Rewatch();
            Rewatch();
        }
        catch (Exception e) { Log.Write("media watch: " + e.Message); }
    }

    /// <summary>The list of apps with media changed (an app opened, closed or restarted): listen to exactly those.</summary>
    static void Rewatch()
    {
        try
        {
            if (mgr == null) return;
            lock (watched)
            {
                foreach (var (s, h) in watched) try { s.PlaybackInfoChanged -= h; } catch { }
                watched.Clear();
                foreach (var s in mgr.GetSessions())
                {
                    Windows.Foundation.TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> h = (_, _) => Update();
                    s.PlaybackInfoChanged += h;
                    watched.Add((s, h));
                }
            }
            Update();
        }
        catch (Exception e) { Log.Write("media watch: " + e.Message); }
    }

    static void Update()
    {
        bool now = false;
        lock (watched)
            foreach (var (s, _) in watched)
                try { if (s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) { now = true; break; } }
                catch { } // a session that just closed
        bool was;
        lock (watched)
        {
            was = Playing;
            Playing = now;
            // Something already playing when SoundBeam starts isn't a new play: don't grab the headphones for it.
            if (!started) { started = true; return; }
        }
        if (now != was) PlayingChanged?.Invoke();
        if (!now && was) stoppedAt = DateTime.UtcNow;
        // Playing again within a moment is the next track or video, not a new press of play.
        if (now && !was && DateTime.UtcNow - stoppedAt > TimeSpan.FromSeconds(1.5)) PlaybackStarted?.Invoke();
    }

    /// <summary>Play, pause and skip from an AirPlay speaker's buttons, for the app Windows' media keys would control.</summary>
    internal static async Task Command(Speakers.AirPlay.RemoteAction action)
    {
        try
        {
            var s = (await GlobalSystemMediaTransportControlsSessionManager.RequestAsync()).GetCurrentSession();
            if (s == null) return;
            switch (action)
            {
                case Speakers.AirPlay.RemoteAction.PlayPause: await s.TryTogglePlayPauseAsync(); break;
                case Speakers.AirPlay.RemoteAction.Play: await s.TryPlayAsync(); break;
                case Speakers.AirPlay.RemoteAction.Pause: await s.TryPauseAsync(); break;
                case Speakers.AirPlay.RemoteAction.Stop: await s.TryStopAsync(); break;
                case Speakers.AirPlay.RemoteAction.Next: await s.TrySkipNextAsync(); break;
                case Speakers.AirPlay.RemoteAction.Previous: await s.TrySkipPreviousAsync(); break;
            }
        }
        catch (Exception e) { Log.Write("media: " + e.Message); }
    }

    public static async Task PauseAll()
    {
        try
        {
            var mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var s in mgr.GetSessions())
            {
                var info = s.GetPlaybackInfo();
                if (info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    Log.Write($"pausing {s.SourceAppUserModelId}");
                    await s.TryPauseAsync();
                }
            }
        }
        catch (Exception e) { Log.Write("pause: " + e.Message); }
    }
}
