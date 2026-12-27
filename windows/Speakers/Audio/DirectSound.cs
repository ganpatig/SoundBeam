using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers.Audio;

/// <summary>
/// This PC's sound for someone who can't wait: a phone that listens to a film. What Windows hands over goes out at once,
/// at the sound card's rate and clock, without the steady clock (and the 40 ms) that speakers get. The phone makes up for
/// the rest. When nothing has played for two seconds nothing is sent: a paused film doesn't keep two devices' Wi-Fi awake.
/// </summary>
internal sealed class DirectSound
{
    /// <summary>More than this many frames a second only make the packets bigger.</summary>
    public const int MostRate = 48000;
    const double Rests = 2;
    /// <summary>Windows' silence isn't all zeros: where something is mixed or adjusted it's up to one step of 16 bits off.</summary>
    const float Silence = 1.5f / 32768;

    Equalizer? _eq;
    IReadOnlyList<float>? _gains;
    int _rate;
    double _sentTo = double.NegativeInfinity, _heardAt = double.NegativeInfinity, _gotAt = double.NegativeInfinity;

    // Only for sound cards that run faster than MostRate
    SincResampler? _slower;
    float[] _in = [], _out = [];
    int _have;
    double _pos, _step;

    int OutRate => Math.Min(_rate, MostRate);

    /// <summary>There has been something to hear lately.</summary>
    public bool Plays(double now) => now - _heardAt <= Rests;

    /// <summary>The sound card's rate, and the speakers' equalizer (its own runs at another rate).</summary>
    void Prepare(int rate, Equalizer speakers)
    {
        if (rate != _rate)
        {
            _rate = rate;
            _eq = new Equalizer(rate);
            _gains = null;
            _slower = null;
            if (rate > MostRate)
            {
                _step = (double)rate / MostRate;
                _slower = new SincResampler(_step);
                _in = new float[(SincResampler.HalfTaps * 2 + rate / 10) * 2];
                _have = SincResampler.HalfTaps;
                _pos = SincResampler.HalfTaps;
            }
        }
        if (_gains != speakers.Gains) _eq!.Set(_gains = speakers.Gains);
    }

    /// <summary>A packet from Windows: stereo, its first frame was played at <paramref name="time"/>.</summary>
    public void Take(ReadOnlySpan<float> stereo, int rate, double time, double now, Equalizer speakers, Action<PcmBlock> send)
    {
        Prepare(rate, speakers);
        _gotAt = now;
        bool sound = false;
        foreach (float v in stereo) if (MathF.Abs(v) > Silence) { sound = true; break; }
        if (sound) _heardAt = now;
        else if (!Plays(now)) return;
        ReadOnlySpan<float> lr = _slower == null ? Copy(stereo) : Slower(stereo);
        if (lr.Length == 0) return;
        Span<float> own = _out.AsSpan(0, lr.Length);
        _eq!.Process(own);
        var pcm = new short[own.Length];
        for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Clamp(MathF.Round(own[i] * 32767f), short.MinValue, short.MaxValue);
        _sentTo = now;
        send(new PcmBlock(pcm, time, OutRate));
    }

    /// <summary>Windows hands over nothing while nothing plays. The listener gets silence for a moment, so the sound ends and doesn't tear off.</summary>
    public void Idle(double now, Action<PcmBlock> send)
    {
        if (_rate == 0 || now - _gotAt < 0.025 || !Plays(now)) return;
        int n = Math.Min((int)((now - _sentTo) * OutRate), OutRate / 20);
        if (n < OutRate / 200) return;
        _sentTo = now;
        send(new PcmBlock(new short[n * 2], now, OutRate));
    }

    ReadOnlySpan<float> Copy(ReadOnlySpan<float> stereo)
    {
        if (_out.Length < stereo.Length) _out = new float[stereo.Length];
        stereo.CopyTo(_out);
        return _out.AsSpan(0, stereo.Length);
    }

    ReadOnlySpan<float> Slower(ReadOnlySpan<float> stereo)
    {
        int n = Math.Min(stereo.Length / 2, _in.Length / 2 - _have);
        stereo[..(n * 2)].CopyTo(_in.AsSpan(_have * 2));
        _have += n;
        int frames = (int)Math.Floor((_have - SincResampler.HalfTaps - 1 - _pos) / _step) + 1;
        if (frames <= 0) return [];
        if (_out.Length < frames * 2) _out = new float[frames * 2];
        _slower!.Process(_in.AsSpan(0, _have * 2), 0, ref _pos, _step, _out, frames);
        // Kept: what the filter still needs of these
        int done = Math.Min((int)_pos - SincResampler.HalfTaps, _have);
        if (done > 0)
        {
            _in.AsSpan(done * 2, (_have - done) * 2).CopyTo(_in);
            _have -= done;
            _pos -= done;
        }
        return _out.AsSpan(0, frames * 2);
    }
}
