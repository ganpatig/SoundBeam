using System.Runtime.InteropServices;

namespace SoundBeam;

/// <summary>
/// Tells when this PC goes to sleep. .NET's own event for it never comes on PCs with Modern Standby (most laptops of
/// today): there Windows only tells the apps that register for it, as this does.
/// </summary>
public sealed class SleepWatch : IDisposable
{
    delegate uint Callback(nint context, uint what, nint setting);
    [StructLayout(LayoutKind.Sequential)] struct Subscription { public Callback Callback; public nint Context; }
    [DllImport("powrprof.dll")] static extern uint PowerRegisterSuspendResumeNotification(uint flags, in Subscription recipient, out nint registration);
    [DllImport("powrprof.dll")] static extern uint PowerUnregisterSuspendResumeNotification(nint registration);
    const uint ByCallback = 2, GoesToSleep = 4;

    readonly Callback heard; // kept here, so it's still there when Windows calls
    nint registration;

    /// <param name="sleeps">Windows waits about two seconds for it. It comes on a thread of its own.</param>
    public SleepWatch(Action sleeps)
    {
        heard = (_, what, _) =>
        {
            try { if (what == GoesToSleep) sleeps(); }
            catch (Exception e) { Log.Write("sleep: " + e.Message); }
            return 0;
        };
        uint error = PowerRegisterSuspendResumeNotification(ByCallback, new Subscription { Callback = heard }, out registration);
        if (error != 0) Log.Write($"sleep: Windows won't tell (error {error})");
    }

    internal bool Registered => registration != 0;

    public void Dispose()
    {
        if (registration != 0) PowerUnregisterSuspendResumeNotification(registration);
        registration = 0;
    }
}
