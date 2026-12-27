using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace SoundBeam.Speakers.AirPlay;

/// <summary>Announces a service on the local network through Windows' own mDNS responder (Windows 10 1809 and later).</summary>
internal static class DnsSd
{
    private const uint Pending = 9506; // DNS_REQUEST_PENDING: the answer comes to the callback

    [StructLayout(LayoutKind.Sequential)]
    private struct Request
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr Instance;
        public IntPtr Callback;
        public IntPtr Context;
        public IntPtr Credentials;
        [MarshalAs(UnmanagedType.Bool)] public bool Unicast;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void Completed(uint status, IntPtr context, IntPtr instance);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DnsServiceConstructInstance(string service, string host, IntPtr ip4, IntPtr ip6, ushort port, ushort priority,
        ushort weight, uint count, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);

    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern void DnsServiceFreeInstance(IntPtr instance);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceRegister(ref Request request, IntPtr cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)] private static extern uint DnsServiceDeRegister(ref Request request, IntPtr cancel);

    /// <summary>Windows calls back on its own thread, some time later: the delegates have to outlive the calls.</summary>
    private static readonly List<Completed> Alive = new();

    /// <summary>Announces <paramref name="name"/> until disposed; null (and a log line) if Windows can't.</summary>
    /// <param name="type">For example "_dacp._tcp".</param>
    /// <param name="local">This PC's address on the network to announce it on; null: on every network, a VPN's too. Whoever
    /// asks for this PC's name gets its address on the network they asked on (tried out on Windows 11; a name of our own
    /// with an address given here gets no answer at all).</param>
    public static IDisposable? Publish(string name, string type, int port, (string Key, string Value)[] txt, Action<string> log, IPAddress? local = null)
    {
        IntPtr instance = IntPtr.Zero;
        try
        {
            instance = DnsServiceConstructInstance($"{name}.{type}.local", Environment.MachineName + ".local", IntPtr.Zero, IntPtr.Zero, (ushort)port, 0, 0,
                (uint)txt.Length, txt.Select(t => t.Key).ToArray(), txt.Select(t => t.Value).ToArray());
            if (instance == IntPtr.Zero) throw new InvalidOperationException("no service instance");
            var request = NewRequest(instance, $"announcing {type}", log);
            if (local != null) request.InterfaceIndex = InterfaceOf(local);
            uint r = DnsServiceRegister(ref request, IntPtr.Zero);
            if (r != Pending) throw new InvalidOperationException($"error {r}");
            return new Published(instance, request, log);
        }
        catch (Exception e)
        {
            log($"can't announce {type}: {e.Message}");
            if (instance != IntPtr.Zero) DnsServiceFreeInstance(instance);
            return null;
        }
    }

    /// <summary>The network adapter with this address (0, all of them, if it's gone).</summary>
    private static uint InterfaceOf(IPAddress local)
    {
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            IPInterfaceProperties p = nic.GetIPProperties();
            if (p.UnicastAddresses.Any(u => u.Address.Equals(local))) return (uint)(p.GetIPv4Properties()?.Index ?? 0);
        }
        return 0;
    }

    private static Request NewRequest(IntPtr instance, string what, Action<string> log)
    {
        Completed done = (status, _, copy) =>
        {
            if (status != 0) log($"{what}: error {status}");
            if (copy != IntPtr.Zero) DnsServiceFreeInstance(copy);
        };
        lock (Alive) Alive.Add(done);
        return new Request { Version = 1, Instance = instance, Callback = Marshal.GetFunctionPointerForDelegate(done) };
    }

    private sealed class Published(IntPtr instance, Request registered, Action<string> log) : IDisposable
    {
        private int _gone;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _gone, 1) != 0) return;
            var request = NewRequest(instance, "withdrawing a service", log);
            request.InterfaceIndex = registered.InterfaceIndex;
            DnsServiceDeRegister(ref request, IntPtr.Zero);
        }
    }
}
