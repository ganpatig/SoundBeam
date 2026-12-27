namespace SoundBeam.Speakers;

/// <summary>
/// Moves several speakers together and keeps their balance. A speaker that hits 0 or 100 on the way gets its distance to
/// the others back when the volume returns: turning everything down and up again leaves each speaker as it was.
/// </summary>
public sealed class VolumeGroup
{
    /// <summary>After this long without a change (seconds), or when someone moved one speaker, the balance is taken anew.</summary>
    private const double Fresh = 5;

    private Dictionary<string, int> _base = new(), _last = new();
    private int _moved;
    private double _at = double.NegativeInfinity;

    /// <summary>The new volumes for <paramref name="now"/>, all moved by <paramref name="by"/>.</summary>
    public Dictionary<string, int> Move(IReadOnlyDictionary<string, int> now, int by, double time)
    {
        if (now.Count == 0) return new();
        if (time - _at > Fresh || now.Count != _last.Count || now.Any(x => _last.GetValueOrDefault(x.Key, -1) != x.Value))
        {
            _base = new(now);
            _moved = 0;
        }
        _at = time;
        // Never further than where the last speaker stops moving, so the way back starts at once
        _moved = Math.Clamp(_moved + by, -_base.Values.Max(), 100 - _base.Values.Min());
        _last = _base.ToDictionary(x => x.Key, x => Math.Clamp(x.Value + _moved, 0, 100));
        return new(_last);
    }
}
