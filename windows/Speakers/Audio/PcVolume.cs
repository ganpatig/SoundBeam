using System.Runtime.InteropServices;
using static SoundBeam.CoreAudio;

namespace SoundBeam.Speakers.Audio;

/// <summary>
/// Keeps this PC quiet while its sound plays on speakers (loopback capture is taken before Windows' mute, so the
/// speakers still get everything) and makes Windows' own volume slider the speakers' volume. The volume keys don't come
/// this way: <see cref="VolumeKeys"/> takes them, so Windows never unmutes the PC. This PC's own level and mute are put
/// back afterwards; they're kept in the settings until then, so a crash or a shutdown mid-song doesn't leave it muted.
/// <para>All Core Audio calls run one at a time on pool threads (never in Windows' callback, never on the UI thread).</para>
/// </summary>
public sealed class PcVolume : IAudioEndpointVolumeCallback
{
    /// <summary>While the user moves Windows' slider it isn't moved under their finger; it's put right this long after.</summary>
    private const int LetGoMs = 700;

    private static Guid _ours = Guid.NewGuid();
    private readonly Settings _s;
    private readonly Action<int> _setMaster;
    private readonly Action _toggleMute;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private IAudioEndpointVolume? _ep;
    private string? _id;
    private float _level = -1;
    private int _master;
    private long _userAt = long.MinValue / 2;
    private (float Level, bool Muted)? _news;
    private Timer? _later;

    /// <param name="setMaster">Sets the speakers' master volume (0-100) when the user moves Windows' slider.</param>
    /// <param name="toggleMute">Mutes the speakers or brings them back, when the user mutes in Windows.</param>
    public PcVolume(Settings s, Action<int> setMaster, Action toggleMute, Action<string> log)
    {
        _s = s;
        _setMaster = setMaster;
        _toggleMute = toggleMute;
        _log = log;
    }

    private Task Do(Action a)
    {
        lock (_gate)
            return _tail = _tail.ContinueWith(_ =>
            {
                try { a(); }
                catch (Exception e) { _log("speakers: PC volume: " + e.Message); }
            }, TaskScheduler.Default);
    }

    /// <summary>Quiets output <paramref name="deviceId"/> (null: let go) and shows <paramref name="master"/> on Windows' slider.</summary>
    public Task Hold(string? deviceId, int master) => Do(() =>
    {
        _master = master;
        if (deviceId == _id && _ep != null) return;
        LetGo();
        if (deviceId == null) return;
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            en.GetDevice(deviceId, out var dev);
            try { _ep = Activate<IAudioEndpointVolume>(dev); }
            finally { ReleaseCom(dev); }
        }
        finally { ReleaseCom(en); }
        _id = deviceId;
        // Keep what to put back, unless it's already kept (SoundBeam stopped without putting it back).
        if (_s.Speakers.Restore?.DeviceId != deviceId)
        {
            _ep.GetMasterVolumeLevelScalar(out float level);
            _ep.GetMute(out bool muted);
            _s.Speakers.Restore = new PcRestore { DeviceId = deviceId, Level = level, Muted = muted };
            _s.Save();
        }
        _ep.SetMute(true, ref _ours); // quiet first: the slider then moves without a sound
        _level = master / 100f;
        _ep.SetMasterVolumeLevelScalar(_level, ref _ours);
        _ep.RegisterControlChangeNotify(this);
    });

    /// <summary>The speakers' volume changed: show it on Windows' slider (not while the user is moving that).</summary>
    public void Show(int master)
    {
        _master = master;
        Do(ShowNow);
    }

    private void ShowNow()
    {
        if (_ep == null) return;
        long wait = LetGoMs - (Environment.TickCount64 - Interlocked.Read(ref _userAt));
        if (wait > 0)
        {
            (_later ??= new Timer(_ => Do(ShowNow))).Change(wait + 20, Timeout.Infinite);
            return;
        }
        float level = _master / 100f;
        if (Math.Abs(level - _level) < 0.004f) return;
        _level = level;
        _ep.SetMasterVolumeLevelScalar(_level, ref _ours);
    }

    /// <summary>Puts the PC's own level and mute back.</summary>
    public Task Release() => Do(LetGo);

    private void LetGo()
    {
        if (_ep != null)
        {
            try { _ep.UnregisterControlChangeNotify(this); } catch { }
            ReleaseCom(_ep);
            _ep = null;
            _id = null;
            Restore(_s, _log, evenIfHeard: true);
        }
    }

    /// <summary>
    /// At start-up: SoundBeam ended while it kept this PC quiet (it was stopped, or the PC shut down). Puts the level and
    /// mute back, unless the PC can be heard again already: then someone has set it since, and that counts.
    /// </summary>
    public static void RestoreKept(Settings s, Action<string> log) => Restore(s, log, evenIfHeard: false);

    private static void Restore(Settings s, Action<string> log, bool evenIfHeard)
    {
        if (s.Speakers.Restore is not { } r) return;
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                en.GetDevice(r.DeviceId, out var dev);
                var ep = Activate<IAudioEndpointVolume>(dev);
                ep.GetMute(out bool quiet);
                if (quiet || evenIfHeard)
                {
                    ep.SetMasterVolumeLevelScalar(r.Level, ref _ours);
                    ep.SetMute(r.Muted, ref _ours);
                }
                ReleaseCom(ep);
                ReleaseCom(dev);
            }
            finally { ReleaseCom(en); }
        }
        catch (Exception e) { log("speakers: couldn't put the PC's volume back: " + e.Message); } // the output is gone
        s.Speakers.Restore = null;
        s.Save();
    }

    /// <summary>Windows' volume changed. Ours are ignored; the user's (its slider, a headset's own buttons) become the
    /// speakers' volume, and the PC is muted again (Windows unmutes when its volume is moved).</summary>
    int IAudioEndpointVolumeCallback.OnNotify(IntPtr data)
    {
        try
        {
            if (Marshal.PtrToStructure<Guid>(data) == _ours) return 0;
            bool muted = Marshal.ReadInt32(data, 16) != 0;
            float level = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20));
            Interlocked.Exchange(ref _userAt, Environment.TickCount64);
            bool first;
            lock (_gate)
            {
                first = _news == null;
                _news = (level, muted); // a slider being dragged says a lot: only the newest counts
            }
            if (first) Do(UserMoved);
        }
        catch { }
        return 0;
    }

    private void UserMoved()
    {
        (float Level, bool Muted) n;
        lock (_gate)
        {
            if (_news is not { } x) return;
            n = x;
            _news = null;
        }
        if (_ep == null) return;
        if (!n.Muted) _ep.SetMute(true, ref _ours);
        if (Math.Abs(n.Level - _level) >= 0.005f)
        {
            _level = n.Level;
            _setMaster((int)Math.Round(n.Level * 100));
        }
        // This PC is kept muted, so muting in Windows shows up as an unmute at the same level.
        else if (!n.Muted) _toggleMute();
    }
}
