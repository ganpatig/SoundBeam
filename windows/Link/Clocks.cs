namespace SoundBeam;

/// <summary>
/// Tells a device whose clock is wrong from a message that's only old. One may have waited while this device or the network
/// slept, or have been recorded by someone. A wrong clock is always wrong by the same; whatever is old gets older.
/// </summary>
internal sealed class Clocks
{
    /// <summary>Older messages don't count, so a recorded one is worth nothing later.</summary>
    static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);
    readonly Dictionary<string, (TimeSpan Off, double At, bool Sure)> strange = new();

    /// <summary>This device's message is so old by its clock. True: it counts.</summary>
    /// <param name="now">Seconds, by a clock that nobody sets.</param>
    public bool Counts(string device, TimeSpan old, double now)
    {
        if (old.Duration() <= Fresh)
        {
            strange.Remove(device);
            return true;
        }
        if (!strange.TryGetValue(device, out var before) || (before.Off - old).Duration() > TimeSpan.FromSeconds(3)) strange[device] = (old, now, false);
        else if (now - before.At > 5) strange[device] = before with { Sure = true };
        return false;
    }

    /// <summary>By so much a device's clock is wrong, or null.</summary>
    public TimeSpan? Off
    {
        get
        {
            foreach (var x in strange.Values) if (x.Sure) return x.Off;
            return null;
        }
    }
}
