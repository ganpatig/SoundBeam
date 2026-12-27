using SoundBeam.Speakers.Discovery;

namespace SoundBeam.Speakers.Streaming;

/// <summary>
/// A block of audio on its way to the network: interleaved stereo 16-bit (44.1 kHz, except for a phone that listens), and
/// the time (seconds, on the session clock) at which its first frame was captured. Blocks are shared by every output and
/// must not be modified.
/// </summary>
public sealed class PcmBlock(short[] pcm, double time, int rate = NetworkSession.Rate)
{
    public int Rate { get; } = rate;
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
    private readonly VolumeLink _volume;
    private volatile bool _started;
    private double _delay;

    protected NetOutput(NetDevice device)
    {
        Device = device;
        _volume = new VolumeLink(() => Session?.Now ?? 0);
    }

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

    /// <summary>
    /// The delay this kind of output needs before anything else: AirPlay's buffer, so its packets arrive before
    /// they're due. A speaker's own delay setting comes on top (<see cref="NetworkSession.Add"/>). Outputs that hand
    /// audio over as it comes (HTTP streams, SoundBeam Live) need none: the speaker buffers it.
    /// </summary>
    public virtual double MinDelaySeconds => 0;

    /// <summary>How long after <see cref="OutputState.Playing"/> the sound can really be heard: until then this PC isn't quieted.</summary>
    /// <remarks>AirPlay plays its buffer first. A stream starts with what was heard in the last seconds, or silence if nothing was yet.</remarks>
    public double StartsAfter => DelaySeconds + (Device.Protocol is NetProtocol.Dlna or NetProtocol.Sonos or NetProtocol.Heos or NetProtocol.Cast
        ? Math.Max(0, HttpStreamServer.HeadStart - (Session.Now - Session.StartedAt)) : 0);

    protected internal NetworkSession Session { get; private set; } = null!;

    /// <summary>The song's own title for receivers that show title and artist apart (else SoundBeam).</summary>
    protected string SongTitle => Session.Song?.Title is { Length: > 0 } t ? t : Session.Title;

    internal void Attach(NetworkSession session) => Session = session;

    /// <summary>
    /// The speaker itself ended playback (stopped there, or another app took it over): not a drop-out, so it isn't
    /// reconnected. <see cref="State"/> is then <see cref="OutputState.Failed"/> with the reason as the problem.
    /// </summary>
    public bool EndedBySpeaker { get; private set; }

    protected void End(string why)
    {
        EndedBySpeaker = true;
        SetState(OutputState.Failed, why);
    }

    protected void SetState(OutputState state, string? problem = null)
    {
        if (State == state && Problem == problem) return;
        State = state;
        Problem = problem;
        try { StateChanged?.Invoke(this); } catch { }
    }

    private readonly object _runGate = new();
    private readonly ManualResetEventSlim _ran = new();
    private bool _runs;

    /// <summary>Connects and starts playback. Runs on a background thread and may block on network I/O.</summary>
    internal void Run()
    {
        lock (_runGate)
        {
            if (Stopping) return;
            _runs = true;
        }
        try
        {
            SetState(OutputState.Connecting);
            Start();
            _started = true;
            if (State != OutputState.Failed && !Stopping) SetState(OutputState.Playing);
            if (!VolumeSettled) TakeOverVolume();
            if (VolumePollSeconds > 0) new Thread(FollowVolume) { IsBackground = true, Name = $"Volume of {Device.Name}" }.Start();
            if (Session.Song is { } song) try { OnSong(song); } catch { }
        }
        catch (Exception ex)
        {
            Session?.Log($"{Device.Name} ({NetSpeakers.Title(Device.Protocol)}) failed: {ex.Message}");
            if (!Stopping) SetState(OutputState.Failed, ex.Message);
            LetGo();
        }
        finally
        {
            // Let go of while it was still connecting: nothing of it may stay open
            if (Stopping) LetGo();
            _ran.Set();
        }
    }

    private readonly object _ending = new();

    /// <summary>
    /// <see cref="Stop"/>, one at a time. Let go of just as it begins to play, it's ended by two threads: the second would
    /// close the connection while the first still waits for the speaker to say that it has stopped.
    /// </summary>
    private void LetGo()
    {
        lock (_ending) try { Stop(); } catch { }
    }

    protected volatile bool Stopping;

    /// <summary>Nobody wants it any more. <see cref="Shutdown"/> follows.</summary>
    internal void Cancel()
    {
        lock (_runGate) Stopping = true;
    }

    /// <summary>Stops playing there and closes everything. Returns when the speaker is free again (or doesn't answer).</summary>
    internal void Shutdown()
    {
        bool wait;
        lock (_runGate)
        {
            Stopping = true;
            wait = _runs;
        }
        LetGo();
        if (wait) _ran.Wait(TimeSpan.FromSeconds(3));
        SetState(OutputState.Stopped);
    }

    protected abstract void Start();

    /// <summary>Tells the speaker, if it plays, and closes the connection. Also called while <see cref="Start"/> still
    /// runs (closing what it waits for ends it), and then once more after it.</summary>
    protected abstract void Stop();

    /// <summary>New audio from the capture side. Must not block.</summary>
    protected internal virtual void OnBlock(PcmBlock block) { }

    /// <summary>It gets <see cref="OnAtOnce"/> instead of <see cref="OnBlock"/>.</summary>
    protected internal virtual bool InAHurry => false;

    /// <summary>New audio the moment Windows has it, at Windows' rate. Must not block.</summary>
    protected internal virtual void OnAtOnce(PcmBlock block) { }

    /// <summary>The song changed, or every 10 s while playing (AirPlay's progress bar). Must not block.</summary>
    protected internal virtual void OnSong(NowPlaying song) { }

    /// <summary>Called when the HTTP server needs to know which output a fetching client belongs to.</summary>
    public virtual bool FetchesFrom(string host) => false;

    // ------------------------------------------------------------------------------------------ volume
    //
    // The speaker's own volume is the one that counts, as with AirPlay on an iPhone: playing starts at the volume the
    // speaker has, and a change made anywhere (its buttons, its own app, another device) shows up here too. What's sent
    // is only what the user changes in SoundBeam.

    /// <summary>The speaker changed its volume on its own; <see cref="Volume"/> has the new one. Raised on any thread.</summary>
    public event Action<NetOutput>? VolumeReported;

    /// <summary>Called by <see cref="Volume"/> once the speaker is connected; may block.</summary>
    protected abstract void ApplyVolume(int percent);

    /// <summary>The volume the speaker has now (0 while muted), or null if it can't say. Blocks.</summary>
    protected virtual int? ReadVolume() => null;

    /// <summary>How often to ask the speaker for its volume; 0 for one that tells by itself, or can't say.</summary>
    protected virtual double VolumePollSeconds => 0;

    /// <summary>The speaker's volume was already taken over or set while connecting.</summary>
    protected bool VolumeSettled;

    /// <summary>The user set the volume while it was connecting: that counts, not what the speaker has.</summary>
    private volatile bool _chosen;

    /// <summary>The volume used last time, for a speaker that can't say its own.</summary>
    internal void RememberVolume(int percent) => _volume.Remember(percent);

    /// <summary>Playing starts at the speaker's own volume; a speaker that can't say gets the one used last time.</summary>
    protected void TakeOverVolume()
    {
        VolumeSettled = true;
        int? own = null;
        if (!_chosen) try { own = ReadVolume(); }
        catch (Exception ex) { Session?.Log($"{Device.Name}: reading the volume: {ex.Message}"); }
        if (own is not { } v)
        {
            SendVolume(_volume.Value);
            return;
        }
        _volume.TakeOver(v);
        TellVolume();
    }

    /// <summary>
    /// The speaker says its volume is <paramref name="percent"/> (asked, pushed, or moved with its own buttons). An answer
    /// to our own change is ignored; anything else is shown, and never sent back to it.
    /// </summary>
    internal void ReportVolume(int percent)
    {
        if (_volume.Hear(percent)) TellVolume();
    }

    private void TellVolume()
    {
        try { VolumeReported?.Invoke(this); } catch { }
    }

    private void FollowVolume()
    {
        while (!Stopping && State != OutputState.Failed)
        {
            Thread.Sleep(TimeSpan.FromSeconds(VolumePollSeconds));
            if (Stopping) return;
            int asked = _volume.Changes;
            int? v = null;
            try { v = ReadVolume(); } catch { } // not answering: the speaker's connection notices if it's gone
            if (v is { } said && _volume.Hear(said, asked)) TellVolume();
        }
    }

    /// <summary>0-100. Values are sent in order, newest wins, without blocking the caller.</summary>
    public int Volume
    {
        get => _volume.Value;
        set
        {
            if (_started) SendVolume(value);
            else
            {
                _volume.Remember(value);
                _chosen = true;
            }
        }
    }

    /// <summary>A volume the speaker gets some other way than <see cref="ApplyVolume"/>: its answer isn't news.</summary>
    protected void VolumeSent(int percent) => _volume.Sent(percent);

    /// <summary>Sends the volume now and returns once the speaker has it (for calibration).</summary>
    public void ApplyVolumeNow()
    {
        if (!_started) return;
        int v = Volume;
        VolumeSent(v);
        Apply(v);
        VolumeSent(v);
    }

    private void Apply(int percent)
    {
        try { ApplyVolume(percent); }
        catch (Exception ex) { Session.Log($"{Device.Name}: volume failed: {ex.Message}"); }
    }

    private void SendVolume(int percent)
    {
        if (!_volume.Choose(percent)) return; // it's being sent already: the newest value is taken next
        Task.Run(async () =>
        {
            while (!Stopping && _volume.Take() is { } v)
            {
                Apply(v);
                await Task.Delay(15).ConfigureAwait(false);
            }
            // Somebody else may have changed it in the same moment: their word counts once ours has settled
            await Task.Delay(TimeSpan.FromSeconds(VolumeLink.Settle + 0.05)).ConfigureAwait(false);
            if (!Stopping && _volume.HearLate()) TellVolume();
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

/// <summary>
/// Makes a delay change take effect on a speaker fed a stream as it plays (HTTP, SoundBeam Live, AriaCast). Such a
/// speaker plays at its own steady pace from its buffer, so handing the audio over later or sooner changes nothing by
/// itself, until the buffer runs dry or overflows. So more delay goes in as that much silence and less delay leaves
/// that much audio out: the speaker's timing moves with the setting and its buffer stays as full as it was.
/// </summary>
public sealed class StreamDelay
{
    private double _applied = double.NaN;
    private long _skip;

    /// <summary>
    /// Call before each piece of audio with the delay set now. Returns how many frames of silence to send before it
    /// (more delay); frames to leave out (less delay) are taken by <see cref="Skip"/>. <paramref name="rate"/>: frames
    /// per second, the same every time.
    /// </summary>
    public int Follow(double delaySeconds, int rate)
    {
        if (double.IsNaN(_applied))
        {
            _applied = delaySeconds;
            return 0;
        }
        long frames = (long)Math.Round((delaySeconds - _applied) * rate);
        if (frames == 0) return 0;
        _applied += (double)frames / rate;
        if (frames < 0)
        {
            _skip -= frames;
            return 0;
        }
        // Audio still waiting to be left out cancels out first.
        long undo = Math.Min(frames, _skip);
        _skip -= undo;
        return (int)Math.Min(frames - undo, rate * 10L);
    }

    /// <summary>How many of the next <paramref name="available"/> frames to leave out.</summary>
    public int Skip(int available)
    {
        int n = (int)Math.Min(_skip, available);
        _skip -= n;
        return n;
    }
}
