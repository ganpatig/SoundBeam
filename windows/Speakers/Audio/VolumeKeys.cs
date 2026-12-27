using System.Runtime.InteropServices;

namespace SoundBeam.Speakers.Audio;

/// <summary>
/// The volume up, down and mute keys, while this PC plays on speakers.
/// <para>
/// SoundBeam registers exactly these three keys as system hotkeys and gives them back when playing ends. Windows hands a
/// registered key to that one program and does nothing with it itself: its own volume doesn't move, its volume picture
/// doesn't show, and a PC that is kept quiet stays quiet. No keyboard hook is involved, so no other key is ever seen,
/// and nothing here needs a driver or administrator rights.
/// </para>
/// </summary>
/// <param name="step">Volume keys pressed: how many steps up (or down, negative). A held key comes in as steps too.</param>
/// <param name="mute">The mute key.</param>
public sealed class VolumeKeys(Action<int> step, Action mute, Action<string> log) : IDisposable
{
    private const uint Mute = 0xAD, Down = 0xAE, Up = 0xAF; // VK_VOLUME_*
    private const uint WmHotKey = 0x0312, WmQuit = 0x0012;

    private readonly object _gate = new();
    private Thread? _thread;
    private uint _threadId;
    private volatile bool _held;

    /// <summary>The keys come to SoundBeam now (at least up and down; another program may have taken one of them).</summary>
    public bool Held => _held;

    /// <summary>Takes the keys (true) or gives them back to Windows.</summary>
    public void Hold(bool on)
    {
        lock (_gate)
        {
            if (on == (_thread != null)) return;
            if (!on)
            {
                PostThreadMessage(_threadId, WmQuit, 0, 0);
                _thread!.Join(1000);
                _thread = null;
                return;
            }
            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() => Run(ready)) { IsBackground = true, Name = "Volume keys", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
            ready.Wait(2000);
        }
    }

    private void Run(ManualResetEventSlim ready)
    {
        _threadId = GetCurrentThreadId();
        PeekMessage(out _, 0, 0, 0, 0); // makes this thread's message queue, so Hold(false) can reach it
        var got = new List<uint>();
        foreach (uint key in new[] { Up, Down, Mute })
            if (RegisterHotKey(0, (int)key, 0, key)) got.Add(key);
        _held = got.Contains(Up) && got.Contains(Down);
        if (got.Count < 3) log($"speakers: another program has some of the volume keys ({got.Count} of 3 are free): Windows' slider is followed for those");
        ready.Set();
        while (GetMessage(out var m, 0, 0, 0) > 0)
        {
            if (m.Message != WmHotKey) continue;
            int up = 0, toggles = 0;
            Count((uint)m.WParam);
            // A held key can come faster than the speakers are told: take what's waiting in one go
            while (PeekMessage(out m, 0, WmHotKey, WmHotKey, 1)) Count((uint)m.WParam);
            try
            {
                if (toggles % 2 == 1) mute();
                if (up != 0) step(up);
            }
            catch (Exception e) { log("speakers: volume keys: " + e); }

            void Count(uint key)
            {
                if (key == Up) up++;
                else if (key == Down) up--;
                else if (key == Mute) toggles++;
            }
        }
        _held = false;
        foreach (uint key in got) UnregisterHotKey(0, (int)key);
    }

    public void Dispose() => Hold(false);

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg { public nint Window; public uint Message; public nint WParam, LParam; public uint Time; public int X, Y; }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint window, int id);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg m, nint window, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out Msg m, nint window, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint message, nint w, nint l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
