using SoundBeam.Speakers.Discovery;

namespace SoundBeam.Speakers.Streaming;

/// <summary>
/// A block of audio on its way to the network: 44.1 kHz interleaved stereo 16-bit, and the time
/// (seconds, on the session clock) at which its first frame was captured. Blocks are shared by
/// every output and must not be modified.
/// </summary>
public sealed class PcmBlock(short[] pcm, double time)
{
    public short[] Pcm { get; } = pcm;
    public int Frames => Pcm.Length / 2;
    public double Time { get; } = time;
}

/// <summary>The playing song, as Windows' media controls tell it (title, artist, cover, position).</summary>
public sealed record NowPlaying(string? Title, string? Artist, string? Album, double DurationSeconds, double PositionSeconds,
    double PositionAt, bool Playing, byte[]? ArtJpeg)
{
    /// <summary>"Artist - Title", or whichever of them is known.</summary>
    public string DisplayTitle => string.Join(" - ", new[] { Artist, Title }.Where(x => !string.IsNullOrWhiteSpace(x)));

    /// <summary>Where the song is at <paramref name="now"/> (session clock).</summary>
    public double PositionAtTime(double now) => Playing ? PositionSeconds + (now - PositionAt) : PositionSeconds;

    /// <summary>What a receiver needs to redraw (the position alone doesn't count).</summary>
    public string Key => $"{Title}|{Artist}|{Album}|{ArtJpeg?.Length}";
}

public enum OutputState { Connecting, Playing, WaitingForPin, Failed, Stopped }

/// <summary>
/// One network speaker that is being fed. Everything a protocol needs to know about timing is
/// <see cref="DelaySeconds"/>: audio captured at time t is handed to the network at t + delay (or, for
/// AirPlay, scheduled to play at t + delay), so a speaker whose own buffering adds N seconds plays it at
/// t + delay + N. Auto-sync measures N with the microphone and chooses the delays.
/// </summary>
public abstract class NetOutput
{
    private readonly object _volumeGate = new();
    private int _volume = 50;
    private int? _pendingVolume;
    private bool _volumeWorker;
    private volatile bool _started;
    private double _delay;

    protected NetOutput(NetDevice device) => Device = device;

    public NetDevice Device { get; }

    public OutputState State { get; private set; } = OutputState.Connecting;

    public string? Problem { get; private set; }

    /// <summary>Raised (on any thread) when <see cref="State"/> changes.</summary>
    public event Action<NetOutput>? StateChanged;

    public double DelaySeconds
    {
        get => Volatile.Read(ref _delay);
        set => Volatile.Write(ref _delay, Math.Max(0, value));
    }

    /// <summary>Send silence instead of the audio (used while auto-sync listens to another speaker).</summary>
    public volatile bool Muted;

    /// <summary>The shortest delay this kind of output can be given.</summary>
    public virtual double MinDelaySeconds => 0.05;

    protected internal NetworkSession Session { get; private set; } = null!;

    /// <summary>The song's own title for receivers that show title and artist apart (else SoundBeam).</summary>
    protected string SongTitle => Session.Song?.Title is { Length: > 0 } t ? t : Session.Title;

    internal void Attach(NetworkSession session) => Session = session;

    protected void SetState(OutputState state, string? problem = null)
    {
        if (State == state && Problem == problem) return;
        State = state;
        Problem = problem;
        try { StateChanged?.Invoke(this); } catch { }
    }

    /// <summary>Connects and starts playback. Runs on a background thread and may block on network I/O.</summary>
    internal void Run()
    {
        try
        {
            SetState(OutputState.Connecting);
            Start();
            _started = true;
            if (State != OutputState.Failed && !Stopping) SetState(OutputState.Playing);
            SendVolumeLater();
            if (Session.Song is { } song) try { OnSong(song); } catch { }
        }
        catch (Exception ex)
        {
            Session?.Log($"{Device.Name} ({NetSpeakers.Title(Device.Protocol)}) failed: {ex.Message}");
            if (!Stopping) SetState(OutputState.Failed, ex.Message);
            try { Stop(); } catch { }
        }
    }

    protected volatile bool Stopping;

    internal void Shutdown()
    {
        Stopping = true;
        try { Stop(); } catch { }
        SetState(OutputState.Stopped);
    }

    protected abstract void Start();

    protected abstract void Stop();

    /// <summary>New audio from the capture side. Must not block.</summary>
    protected internal virtual void OnBlock(PcmBlock block) { }

    /// <summary>The song changed, or every 10 s while playing (AirPlay's progress bar). Must not block.</summary>
    protected internal virtual void OnSong(NowPlaying song) { }

    /// <summary>Called when the HTTP server needs to know which output a fetching client belongs to.</summary>
    public virtual bool FetchesFrom(string host) => false;

    /// <summary>Called by <see cref="Volume"/> once the speaker is connected; may block.</summary>
    protected abstract void ApplyVolume(int percent);

    /// <summary>0-100. Values are sent in order, newest wins, without blocking the caller.</summary>
    public int Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 100);
            if (_started) SendVolumeLater();
        }
    }

    /// <summary>Sends the volume now and returns once the speaker has it (for calibration).</summary>
    public void ApplyVolumeNow()
    {
        if (!_started) return;
        try { ApplyVolume(_volume); } catch (Exception ex) { Session?.Log($"{Device.Name}: volume failed: {ex.Message}"); }
    }

    private void SendVolumeLater()
    {
        lock (_volumeGate)
        {
            _pendingVolume = _volume;
            if (_volumeWorker) return;
            _volumeWorker = true;
        }
        Task.Run(() =>
        {
            while (true)
            {
                int v;
                lock (_volumeGate)
                {
                    if (_pendingVolume == null || Stopping)
                    {
                        _volumeWorker = false;
                        return;
                    }
                    v = _pendingVolume.Value;
                    _pendingVolume = null;
                }
                try { ApplyVolume(v); } catch (Exception ex) { Session?.Log($"{Device.Name}: volume failed: {ex.Message}"); }
                Thread.Sleep(30);
            }
        });
    }

    /// <summary>Drops <paramref name="block"/> into <paramref name="queue"/>, discarding the oldest if it is full.</summary>
    protected static void Offer(System.Collections.Concurrent.BlockingCollection<PcmBlock> queue, PcmBlock block)
    {
        while (!queue.TryAdd(block)) queue.TryTake(out _);
    }

    /// <summary>Sleeps until the session clock reaches <paramref name="time"/> (at most 10 s, cut short by stopping).</summary>
    protected void WaitUntil(double time)
    {
        double wait = time - Session.Now;
        if (wait <= 0) return;
        int ms = (int)Math.Min(wait * 1000, 10_000);
        if (ms > 0) Thread.Sleep(ms);
    }
}
