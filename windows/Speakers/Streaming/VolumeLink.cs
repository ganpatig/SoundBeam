namespace SoundBeam.Speakers.Streaming;

/// <summary>
/// The volume of one speaker, shared by everyone who can change it: this PC (keys, sliders), the speaker's own buttons,
/// its own app, and your other devices.
/// <para>
/// Speakers answer every change by saying their new volume, some at once, some a moment later, and while a key is held
/// those answers are always a few steps behind. Taken for somebody's wish they pull the volume back, and keys seem to do
/// nothing. So what the speaker says only counts when it can't be an answer: not while a change is on its way, and not
/// when it is one of the values just sent. They answer in order, so once the newest of those has its answer, that's over.
/// </para>
/// </summary>
public sealed class VolumeLink(Func<double> now, int start = 50)
{
    /// <summary>Scales differ a little (AirPlay's decibels, Chromecast's 0 to 1): this close is the same volume.</summary>
    public const int Same = 2;

    /// <summary>How long a speaker may still be answering a change (seconds).</summary>
    public const double EchoFor = 3;

    /// <summary>Some say it twice, or two answers overtake each other: within this time (seconds).</summary>
    public const double Twice = 0.6;

    /// <summary>What it said during a change is looked at again this long after the last one (seconds).</summary>
    public const double Settle = 0.7;

    private readonly object _gate = new();
    /// <summary>Answered: the speaker has said it back.</summary>
    private readonly List<(int Value, double At, bool Answered)> _sent = [];
    /// <summary>What the speaker said back lately.</summary>
    private readonly List<(int Value, double At)> _answers = [];
    /// <summary>It says volumes back as they were sent, to the number. Some have a scale of their own.</summary>
    private bool _exact = true;
    private int _value = Math.Clamp(start, 0, 100);
    private int? _next, _late;
    private int _changes;
    private bool _busy, _ours;

    /// <summary>The volume to show: the newest anyone chose.</summary>
    public int Value { get { lock (_gate) return _value; } }

    /// <summary>Goes up with every change made here, and once more when the speaker has it. For <see cref="Hear"/>.</summary>
    public int Changes { get { lock (_gate) return _changes; } }

    /// <summary>The volume used last time, for a speaker that can't say its own.</summary>
    public void Remember(int v)
    {
        lock (_gate) _value = Math.Clamp(v, 0, 100);
    }

    /// <summary>Somebody picks a volume here. True: start sending (<see cref="Take"/> until it's null); else someone already does.</summary>
    public bool Choose(int v)
    {
        lock (_gate)
        {
            _value = Math.Clamp(v, 0, 100);
            _next = _value;
            _late = null;
            _ours = true;
            _changes++;
            if (_busy) return false;
            return _busy = true;
        }
    }

    /// <summary>The value to send now; null when the speaker has the newest. In between there may have been many: only the newest goes out.</summary>
    public int? Take()
    {
        lock (_gate)
        {
            // The one before has only just arrived: its answer comes from now on
            if (_sent.Count > 0) _sent[^1] = _sent[^1] with { At = now() };
            if (_next is not { } v)
            {
                _busy = false;
                _changes++;
                return null;
            }
            _next = null;
            Note(v);
            return v;
        }
    }

    /// <summary>A volume that went out some other way (AirPlay wants one before the sound starts).</summary>
    public void Sent(int v)
    {
        lock (_gate)
        {
            _changes++;
            Note(v);
        }
    }

    private void Note(int v)
    {
        Forget();
        // The same once more, as with a key held at the top: one answer does for both
        if (_sent.Count > 0 && _sent[^1].Value == v) _sent[^1] = _sent[^1] with { At = now() };
        else _sent.Add((v, now(), false));
    }

    private void Forget()
    {
        double t = now();
        _sent.RemoveAll(s => t - s.At > EchoFor);
    }

    /// <summary>The speaker says its volume. True if that's somebody else's change: <see cref="Value"/> has it now, and it isn't sent back.</summary>
    /// <param name="asked">When it was asked for its volume: <see cref="Changes"/> at that moment. An answer to a question from
    /// before a change says nothing about now, however late it comes.</param>
    public bool Hear(int v, int? asked = null)
    {
        v = Math.Clamp(v, 0, 100);
        lock (_gate)
        {
            if (asked is { } n && (n != _changes || _busy)) return false;
            _late = null;
            if (IsAnswer(v)) return false;
            if (_busy || Recent()) { _late = v; return false; }
            return Accept(v);
        }
    }

    /// <summary>For a moment after the last change: what the speaker said meanwhile, if it turns out to be someone else's change.</summary>
    public bool HearLate()
    {
        lock (_gate)
        {
            if (_late is not { } v || _busy || Recent()) return false;
            _late = null;
            return !IsAnswer(v) && Accept(v);
        }
    }

    /// <summary>Playing starts there: the speaker's own volume counts, unless one was already picked here.</summary>
    public void TakeOver(int v)
    {
        lock (_gate)
        {
            _value = Math.Clamp(v, 0, 100);
            _ours = false;
        }
    }

    private bool Recent() => _sent.Count > 0 && now() - _sent[^1].At < Settle;

    /// <summary>One of the values just sent, said back? Not any more once the newest was, and nothing came for a moment after that.</summary>
    private bool IsAnswer(int v)
    {
        Forget();
        double t = now();
        if (!_sent.Exists(s => Math.Abs(s.Value - v) <= Same)) return false;
        if (_sent.TrueForAll(s => s.Answered) && t - _answers[^1].At > Twice) return false;
        _answers.RemoveAll(a => t - a.At > Twice);
        if (!_sent.Exists(s => s.Value == v)) _exact = false;
        bool Alike((int Value, double At, bool Answered) s) => _exact ? s.Value == v : Math.Abs(s.Value - v) <= Same;
        int next = _sent.FindIndex(s => !s.Answered);
        // The newest, and none before was like it: that's the last answer. Some speakers leave out those before.
        if (Alike(_sent[^1]) && _sent.Count(Alike) == 1)
            for (int i = 0; i < _sent.Count; i++) _sent[i] = _sent[i] with { Answered = true };
        // Else in the order they were sent. The same as a moment ago may be the same answer once more.
        else if (next >= 0 && Alike(_sent[next]) && !_answers.Exists(a => a.Value == v)) _sent[next] = _sent[next] with { Answered = true };
        _answers.Add((v, t));
        return true;
    }

    private bool Accept(int v)
    {
        Forget();
        if (Math.Abs(v - _value) <= (_sent.Count > 0 ? Same : _ours ? 1 : 0)) return false;
        _value = v;
        _ours = false;
        return true;
    }
}
