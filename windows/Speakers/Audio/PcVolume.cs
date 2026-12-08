using System.Runtime.InteropServices;
using static SoundBeam.CoreAudio;

namespace SoundBeam.Speakers.Audio;

/// <summary>
/// Keeps this PC quiet while its sound plays on speakers (loopback capture is taken before Windows' mute, so the
/// speakers still get everything) and turns Windows' volume keys and slider into the speakers' volume, as the phone's
/// volume keys do. The PC's own level and mute are put back afterwards; they're kept in the settings until then, so a
/// crash or a shutdown mid-song doesn't leave the PC muted.
/// <para>All Core Audio calls run one at a time on pool threads (never in Windows' callback, never on the UI thread).</para>
/// </summary>
public sealed class PcVolume : IAudioEndpointVolumeCallback
{
    private static Guid _ours = Guid.NewGuid();
    private readonly Settings _s;
    private readonly Action<int> _setMaster;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;
    private IAudioEndpointVolume? _ep;
    private string? _id;
    private float _level = -1;

    /// <param name="setMaster">Sets the speakers' master volume (0-100) when the user moves Windows' volume.</param>
    public PcVolume(Settings s, Action<int> setMaster, Action<string> log)
    {
        _s = s;
        _setMaster = setMaster;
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
        _level = master / 100f;
        _ep.SetMasterVolumeLevelScalar(_level, ref _ours);
        _ep.SetMute(true, ref _ours);
        _ep.RegisterControlChangeNotify(this);
    });

    /// <summary>The speakers' master volume changed in SoundBeam: show it on Windows' slider.</summary>
    public Task Show(int master) => Do(() =>
    {
        if (_ep == null) return;
        _level = master / 100f;
        _ep.SetMasterVolumeLevelScalar(_level, ref _ours);
    });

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
        }
        RestoreKept(_s, _log);
    }

    /// <summary>Puts back a level and mute SoundBeam kept (at start-up: after a crash while playing on speakers).</summary>
    public static void RestoreKept(Settings s, Action<string> log)
    {
        if (s.Speakers.Restore is not { } r) return;
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            try
            {
                en.GetDevice(r.DeviceId, out var dev);
                var ep = Activate<IAudioEndpointVolume>(dev);
                ep.SetMasterVolumeLevelScalar(r.Level, ref _ours);
                ep.SetMute(r.Muted, ref _ours);
                ReleaseCom(ep);
                ReleaseCom(dev);
            }
            finally { ReleaseCom(en); }
        }
        catch (Exception e) { log("speakers: couldn't put the PC's volume back: " + e.Message); } // the output is gone
        s.Speakers.Restore = null;
        s.Save();
    }

    /// <summary>Windows' volume changed. Ours are ignored; the user's (keys, slider) become the speakers' volume, and the
    /// PC is muted again (Windows unmutes when the volume goes up).</summary>
    int IAudioEndpointVolumeCallback.OnNotify(IntPtr data)
    {
        try
        {
            if (Marshal.PtrToStructure<Guid>(data) == _ours) return 0;
            bool muted = Marshal.ReadInt32(data, 16) != 0;
            float level = BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, 20));
            Do(() =>
            {
                if (_ep == null) return;
                if (Math.Abs(level - _level) >= 0.005f)
                {
                    _level = level;
                    _setMaster((int)Math.Round(level * 100));
                }
                if (!muted) _ep.SetMute(true, ref _ours);
            });
        }
        catch { }
        return 0;
    }
}
