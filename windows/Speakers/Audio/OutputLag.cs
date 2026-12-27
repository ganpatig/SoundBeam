using System.Runtime.InteropServices;
using static SoundBeam.CoreAudio;

namespace SoundBeam.Speakers.Audio;

/// <summary>
/// When the picture shows that goes with the sound SoundBeam has just heard.
/// <para>
/// A player shows each picture when its sound comes out of the speakers or the headphones, by what Windows tells it about
/// the output: about 20 ms after Windows has taken the sound from the player, and far more with Bluetooth. SoundBeam gets
/// the sound soon after Windows took it. What's left is the time that a phone that listens has to be in step.
/// </para>
/// Found out by playing silence for half a second and asking Windows the same thing.
/// </summary>
internal sealed class OutputLag(Action<string> log)
{
    readonly object _gate = new();
    readonly Dictionary<string, (int? Ms, double Next)> _known = new();
    readonly HashSet<string> _asking = new();

    /// <summary>
    /// Windows hands SoundBeam a packet this long after it took it from the player (ms). 29 were measured with a laptop whose
    /// sound card has effects of its own, 20 are left without them. The difference is far too small to notice.
    /// </summary>
    const int Capture = 25;

    /// <summary>
    /// So many ms after the sound that comes from the output with this id now, its picture shows (less than 0: it has shown
    /// already), or null as long as that isn't known. Returns at once.
    /// </summary>
    /// <param name="plays">Something plays. If not, nothing is asked: silence too could call headphones away from a phone.</param>
    public int? For(string? id, bool plays)
    {
        if (id == null) return null;
        double now = LoopbackFeed.Now;
        lock (_gate)
        {
            bool known = _known.TryGetValue(id, out var k);
            if (plays && (!known || now > k.Next) && _asking.Add(id))
            {
                // A film begins, or goes on: Bluetooth headphones need a moment to find out how late they are, so soon once more
                bool begins = !known || now > k.Next + 30;
                Task.Run(() => Ask(id, begins ? 10 : 120));
            }
            return k.Ms - Capture;
        }
    }

    void Ask(string id, int again)
    {
        int? ms = null;
        try { ms = Measure(id); } catch (Exception e) { log("live: this output's delay: " + e.Message); }
        lock (_gate)
        {
            if (!_known.TryGetValue(id, out var before) || Math.Abs((before.Ms ?? -99) - (ms ?? -99)) > 3)
                log($"live: this PC's own sound is heard {ms?.ToString() ?? "?"} ms after Windows took it, and the picture waits for it");
            _known[id] = (ms, LoopbackFeed.Now + again);
            _asking.Remove(id);
        }
    }

    /// <summary>From when Windows takes a player's sound until it can be heard (ms), as Windows tells players. Blocks for about half a second.</summary>
    public static int? Measure(string id)
    {
        IMMDeviceEnumerator? en = null;
        IMMDevice? dev = null;
        IAudioClient? client = null;
        object? render = null, clock = null;
        IntPtr mix = IntPtr.Zero;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(id, out dev);
            client = Activate<IAudioClient>(dev);
            client.GetMixFormat(out mix);
            int rate = Marshal.ReadInt32(mix, 4);
            client.Initialize(0 /*shared*/, 0, 1_000_000 /*100 ms*/, 0, mix, IntPtr.Zero);
            client.GetBufferSize(out uint size);
            Guid r = typeof(IAudioRenderClient).GUID, c = typeof(IAudioClock).GUID;
            client.GetService(ref r, out render);
            client.GetService(ref c, out clock);
            var ren = (IAudioRenderClient)render;
            var clk = (IAudioClock)clock;
            clk.GetFrequency(out ulong perSecond);
            long written = 0;
            double t0 = LoopbackFeed.Now, taken = double.NegativeInfinity;
            var played = new List<double>();
            bool runs = false;
            while (LoopbackFeed.Now - t0 < 0.6)
            {
                client.GetCurrentPadding(out uint waiting);
                double now = LoopbackFeed.Now - t0;
                // Windows takes a packet at a time: the line through the moments at which it was earliest
                if (runs && now > 0.1) taken = Math.Max(taken, written - waiting - now * rate);
                uint room = size - waiting;
                if (room > 0)
                {
                    ren.GetBuffer(room, out _);
                    ren.ReleaseBuffer(room, AUDCLNT_BUFFERFLAGS_SILENT);
                    written += room;
                }
                if (!runs)
                {
                    client.Start();
                    runs = true;
                }
                if (now > 0.2)
                {
                    clk.GetPosition(out ulong pos, out ulong at);
                    if (pos > 0) played.Add((double)pos / perSecond * rate - (at * 1e-7 - t0) * rate);
                }
                Thread.Sleep(3);
            }
            client.Stop();
            if (played.Count < 10 || double.IsNegativeInfinity(taken)) return null;
            played.Sort();
            double ms = (taken - played[played.Count / 2]) * 1000 / rate;
            return ms is >= 0 and < 1500 ? (int)Math.Round(ms) : null;
        }
        finally
        {
            if (mix != IntPtr.Zero) Marshal.FreeCoTaskMem(mix);
            ReleaseCom(clock);
            ReleaseCom(render);
            ReleaseCom(client);
            ReleaseCom(dev);
            ReleaseCom(en);
        }
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioRenderClient
    {
        void GetBuffer(uint frames, out IntPtr data);
        void ReleaseBuffer(uint frames, uint flags);
    }

    [ComImport, Guid("CD63314F-3FBA-4A1B-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioClock
    {
        void GetFrequency(out ulong perSecond);
        void GetPosition(out ulong position, out ulong qpc);
        void GetCharacteristics(out uint characteristics);
    }
}
