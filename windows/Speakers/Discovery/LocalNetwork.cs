using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SoundBeam.Speakers.Discovery;

/// <summary>The PC's IPv4 interfaces, for sending discovery queries out of every one of them.</summary>
public static class LocalNetwork
{
    public sealed record Interface(IPAddress Address, IPAddress Broadcast, string Name);

    public static List<Interface> Interfaces()
    {
        var list = new List<Interface>();
        try
        {
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                if (!nic.SupportsMulticast) continue;
                foreach (UnicastIPAddressInformation ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    byte[] ip = ua.Address.GetAddressBytes();
                    if (ip[0] == 169 && ip[1] == 254) continue;   // link-local: no DHCP, no speakers
                    byte[] mask = ua.IPv4Mask?.GetAddressBytes() ?? [255, 255, 255, 0];
                    var bc = new byte[4];
                    for (int i = 0; i < 4; i++) bc[i] = (byte)(ip[i] | ~mask[i]);
                    list.Add(new Interface(ua.Address, new IPAddress(bc), nic.Name));
                }
            }
        }
        catch
        {
        }
        return list;
    }

    /// <summary>The PC's address on the network that leads to <paramref name="host"/> (what the speaker should fetch from).</summary>
    public static string LocalAddressFor(string host)
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect(IPAddress.Parse(host), 9);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch
        {
            return Interfaces().FirstOrDefault()?.Address.ToString() ?? "127.0.0.1";
        }
    }

    /// <summary>One UDP socket per interface, bound to its address, for sending multicast / broadcast out of it.</summary>
    public static List<(Interface Iface, Socket Socket)> OpenSockets(bool broadcast)
    {
        var list = new List<(Interface, Socket)>();
        foreach (Interface iface in Interfaces())
        {
            try
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                s.Bind(new IPEndPoint(iface.Address, 0));
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, iface.Address.GetAddressBytes());
                s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4);
                if (broadcast) s.EnableBroadcast = true;
                list.Add((iface, s));
            }
            catch
            {
            }
        }
        return list;
    }

    /// <summary>Collects datagrams from all sockets until the deadline.</summary>
    public static void Receive(IReadOnlyList<Socket> sockets, TimeSpan duration, Action<byte[], IPEndPoint> handle, CancellationToken cancel = default)
    {
        var buf = new byte[9000];
        DateTime end = DateTime.UtcNow + duration;
        while (DateTime.UtcNow < end && !cancel.IsCancellationRequested)
        {
            var ready = sockets.Where(s => s.Available > 0).ToList();
            if (ready.Count == 0)
            {
                var check = sockets.ToList();
                try
                {
                    Socket.Select(check, null, null, 50_000);
                }
                catch
                {
                    Thread.Sleep(50);
                }
                continue;
            }
            foreach (Socket s in ready)
            {
                try
                {
                    EndPoint from = new IPEndPoint(IPAddress.Any, 0);
                    int n = s.ReceiveFrom(buf, ref from);
                    handle(buf.AsSpan(0, n).ToArray(), (IPEndPoint)from);
                }
                catch
                {
                }
            }
        }
    }
}
