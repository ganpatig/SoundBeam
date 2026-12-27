using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SoundBeam;

/// <summary>
/// Tells when a call starts or ends here: an app has the microphone open, by the same records Windows shows its
/// microphone icon from. Windows wakes this when they change; nothing is polled, and the microphone is never touched.
/// </summary>
public sealed class CallWatch : IDisposable
{
    readonly ManualResetEvent stop = new(false);
    volatile bool now;

    public event Action? Changed;
    public bool InCall => now;

    public CallWatch() => new Thread(Run) { IsBackground = true, Name = "Calls" }.Start();

    void Run()
    {
        using var root = Registry.CurrentUser.OpenSubKey(Calls.Root);
        if (root == null) return;
        using var changed = new AutoResetEvent(false);
        while (true)
        {
            // Before reading, so a change in between isn't missed
            int err = RegNotifyChangeKeyValue(root.Handle, true, 1 | 4, changed.SafeWaitHandle, true);
            bool call = Calls.MicInUseBy() != null;
            if (call != now)
            {
                now = call;
                Log.Write(call ? "call: started" : "call: ended");
                try { Changed?.Invoke(); } catch (Exception e) { Log.Write("call: " + e); }
            }
            if (err != 0 || WaitHandle.WaitAny([stop, changed]) == 0) return;
        }
    }

    public void Dispose() => stop.Set();

    [DllImport("advapi32.dll")]
    static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool subtree, uint filter, SafeWaitHandle ev, bool async);
}
