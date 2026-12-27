namespace SoundBeam.Speakers.Audio;

/// <summary>
/// The phone's 10-band equalizer: RBJ peaking filters about an octave wide (Q 1.41). Flat bands are skipped, so a flat
/// equalizer costs nothing, and a preamp takes back half the biggest boost so boosted music doesn't clip.
/// </summary>
public sealed class Equalizer(int rate)
{
    public static readonly int[] Freqs = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public static readonly IReadOnlyList<(string Name, float[] Gains)> Presets =
    [
        ("Flat", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        ("Bass boost", [6, 5, 4, 2, 0, 0, 0, 0, 0, 0]),
        ("Treble boost", [0, 0, 0, 0, 0, 1, 2, 4, 5, 6]),
        ("Vocal", [-2, -2, -1, 1, 3, 4, 3, 1, 0, -1]),
        ("Loudness", [5, 4, 1, 0, -1, 0, 1, 3, 4, 3]),
        ("Acoustic", [3, 3, 2, 1, 1, 1, 2, 3, 3, 2]),
    ];

    public const float MaxDb = 12;
    private const double Q = 1.41;

    private sealed class Band(double b0, double b1, double b2, double a1, double a2)
    {
        // Direct form I state, left and right (doubles: the 31 Hz band's poles sit close to the unit circle)
        private double _xl1, _xl2, _yl1, _yl2, _xr1, _xr2, _yr1, _yr2;

        public void Run(Span<float> lr)
        {
            for (int i = 0; i < lr.Length; i += 2)
            {
                double x = lr[i];
                double y = b0 * x + b1 * _xl1 + b2 * _xl2 - a1 * _yl1 - a2 * _yl2;
                _xl2 = _xl1; _xl1 = x; _yl2 = _yl1; _yl1 = y;
                lr[i] = (float)y;
                x = lr[i + 1];
                y = b0 * x + b1 * _xr1 + b2 * _xr2 - a1 * _yr1 - a2 * _yr2;
                _xr2 = _xr1; _xr1 = x; _yr2 = _yr1; _yr1 = y;
                lr[i + 1] = (float)y;
            }
        }
    }

    private volatile Band[] _bands = [];
    private volatile float _preamp = 1f;

    /// <summary>What was <see cref="Set"/> last: another list each time.</summary>
    public IReadOnlyList<float> Gains { get; private set; } = [];

    /// <summary>Gains in dB, one per band in <see cref="Freqs"/>. Safe to call while audio runs.</summary>
    public void Set(IReadOnlyList<float> gainsDb)
    {
        var bands = new List<Band>();
        float maxBoost = 0;
        for (int i = 0; i < Freqs.Length && i < gainsDb.Count; i++)
        {
            float g = Math.Clamp(gainsDb[i], -MaxDb, MaxDb);
            if (Math.Abs(g) <= 0.05f) continue;
            maxBoost = Math.Max(maxBoost, g);
            double a = Math.Pow(10, g / 40.0);
            double w0 = 2 * Math.PI * Freqs[i] / rate;
            double alpha = Math.Sin(w0) / (2 * Q), cos = Math.Cos(w0);
            double a0 = 1 + alpha / a;
            bands.Add(new Band((1 + alpha * a) / a0, -2 * cos / a0, (1 - alpha * a) / a0, -2 * cos / a0, (1 - alpha / a) / a0));
        }
        _preamp = (float)Math.Pow(10, -(maxBoost / 2) / 20);
        _bands = bands.ToArray();
        Gains = gainsDb.ToArray();
    }

    /// <summary>Filters interleaved stereo in place.</summary>
    public void Process(Span<float> lr)
    {
        Band[] bands = _bands;
        if (bands.Length == 0) return;
        float pre = _preamp;
        if (pre != 1f) for (int i = 0; i < lr.Length; i++) lr[i] *= pre;
        foreach (Band b in bands) b.Run(lr);
    }
}
