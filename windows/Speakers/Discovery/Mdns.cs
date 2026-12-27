using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace SoundBeam.Speakers.Discovery;

/// <summary>A DNS-SD service instance found via mDNS.</summary>
public sealed record MdnsService(string Type, string Instance, string Host, int Port, IReadOnlyDictionary<string, string> Txt);

/// <summary>
/// Small mDNS / DNS-SD browser (PTR, then SRV / TXT / A) that needs no system service or library.
/// Queries go out of every interface from an ephemeral port, so responders answer by unicast
/// ("legacy unicast", RFC 6762 6.7); if port 5353 can be shared, multicast answers are heard too.
/// </summary>
public static class Mdns
{
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const int Port = 5353;
    private const int TypeA = 1, TypePtr = 12, TypeTxt = 16, TypeSrv = 33;

    internal sealed class Collected
    {
        public readonly Dictionary<string, HashSet<string>> Ptr = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, (string Target, int Port)> Srv = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, Dictionary<string, string>> Txt = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> A = new(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, string> Source = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How many records were read, repeats too.</summary>
        public int Records;
        /// <summary>Every address heard, for checks: a name can have more than one.</summary>
        public Action<string>? OnAddress;
    }

    /// <param name="soFar">Told what's complete whenever something new is, long before the search ends.</param>
    public static List<MdnsService> Browse(IReadOnlyList<string> types, TimeSpan timeout, CancellationToken cancel = default, Action<string>? onAddress = null,
        Action<List<MdnsService>>? soFar = null)
    {
        var c = new Collected { OnAddress = onAddress };
        int told = 0;
        void Tell()
        {
            if (soFar == null || c.Records == told) return;
            told = c.Records;
            soFar(Assemble(c, types).Where(s => s.Txt.Count > 0).ToList()); // the rest says what kind it is
        }
        var senders = LocalNetwork.OpenSockets(broadcast: false);
        var sockets = senders.Select(s => s.Socket).ToList();
        Socket? shared = OpenShared5353(senders.Select(s => s.Iface.Address));
        if (shared != null) sockets.Add(shared);
        try
        {
            byte[] q = Query(types.Select(t => (t, TypePtr)).ToList());
            var groupEp = new IPEndPoint(Group, Port);
            for (int round = 0; round < 2; round++)
            {
                foreach (var (_, s) in senders) Try(() => s.SendTo(q, groupEp));
                for (int slice = 0; slice < 6; slice++)
                {
                    LocalNetwork.Receive(sockets, timeout / 12, (d, from) => Parse(d, from.Address.ToString(), c), cancel);
                    Tell();
                }
            }
            FollowUp(senders.Select(s => s.Socket).ToList(), sockets, c, types, cancel);
        }
        finally
        {
            foreach (Socket s in sockets) Try(s.Dispose);
        }
        return Assemble(c, types);
    }

    private static Socket? OpenShared5353(IEnumerable<IPAddress> interfaces)
    {
        try
        {
            var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            s.Bind(new IPEndPoint(IPAddress.Any, Port));
            foreach (IPAddress a in interfaces)
                Try(() => s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, a)));
            return s;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Asks directly for SRV / TXT / A records that did not arrive as additional records.</summary>
    private static void FollowUp(List<Socket> senders, List<Socket> all, Collected c, IReadOnlyList<string> types, CancellationToken cancel)
    {
        var groupEp = new IPEndPoint(Group, Port);
        var qs = new List<(string, int)>();
        foreach (string t in types)
        {
            if (!c.Ptr.TryGetValue(t, out var instances)) continue;
            foreach (string inst in instances)
            {
                if (!c.Srv.ContainsKey(inst)) qs.Add((inst, TypeSrv));
                if (!c.Txt.ContainsKey(inst)) qs.Add((inst, TypeTxt));
                if (c.Srv.TryGetValue(inst, out var srv) && !c.A.ContainsKey(srv.Target)) qs.Add((srv.Target, TypeA));
            }
        }
        if (qs.Count == 0) return;
        foreach (var chunk in qs.Chunk(10))
        {
            byte[] q = Query(chunk.ToList());
            foreach (Socket s in senders) Try(() => s.SendTo(q, groupEp));
        }
        LocalNetwork.Receive(all, TimeSpan.FromMilliseconds(1200), (d, from) => Parse(d, from.Address.ToString(), c), cancel);

        var missingA = c.Srv.Values.Select(v => v.Target).Where(t => !c.A.ContainsKey(t)).Distinct().ToList();
        if (missingA.Count > 0)
        {
            byte[] q = Query(missingA.Select(a => (a, TypeA)).ToList());
            foreach (Socket s in senders) Try(() => s.SendTo(q, groupEp));
            LocalNetwork.Receive(all, TimeSpan.FromMilliseconds(800), (d, from) => Parse(d, from.Address.ToString(), c), cancel);
        }
    }

    private static List<MdnsService> Assemble(Collected c, IReadOnlyList<string> types)
    {
        var out_ = new List<MdnsService>();
        foreach (string t in types)
        {
            if (!c.Ptr.TryGetValue(t, out var instances)) continue;
            foreach (string inst in instances)
            {
                if (!c.Srv.TryGetValue(inst, out var srv)) continue;
                string? host = c.A.GetValueOrDefault(srv.Target) ?? c.Source.GetValueOrDefault(inst);
                if (host == null) continue;
                string label = inst.EndsWith("." + t, StringComparison.OrdinalIgnoreCase) ? inst[..^(t.Length + 1)] : inst;
                out_.Add(new MdnsService(t, label, host, srv.Port, c.Txt.GetValueOrDefault(inst) ?? new Dictionary<string, string>()));
            }
        }
        return out_;
    }

    // --------------------------------------------------------------------- DNS wire format

    internal static byte[] Query(IReadOnlyList<(string Name, int Type)> questions)
    {
        var out_ = new MemoryStream();
        out_.Write([0, 0, 0, 0, 0, (byte)questions.Count, 0, 0, 0, 0, 0, 0]);
        foreach (var (name, type) in questions)
        {
            WriteName(out_, name);
            out_.WriteByte(0);
            out_.WriteByte((byte)type);
            out_.WriteByte(0);
            out_.WriteByte(1);   // class IN
        }
        return out_.ToArray();
    }

    private static void WriteName(Stream out_, string name)
    {
        foreach (string l in SplitName(name))
        {
            byte[] b = Encoding.UTF8.GetBytes(l);
            int n = Math.Min(b.Length, 63);
            out_.WriteByte((byte)n);
            out_.Write(b, 0, n);
        }
        out_.WriteByte(0);
    }

    /// <summary>Instance labels may contain dots; split only the known DNS-SD suffix structure.</summary>
    internal static List<string> SplitName(string name)
    {
        Match m = Regex.Match(name, @"^(.*)\.(_[^.]+)\.(_tcp|_udp)\.local$");
        if (m.Success && m.Groups[1].Value.Length > 0)
            return [m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, "local"];
        return name.Split('.', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    private static (string Name, int Next) ReadName(byte[] d, int start)
    {
        var labels = new List<string>();
        int pos = start, end = -1, jumps = 0;
        while (true)
        {
            int len = d[pos];
            if (len == 0) { pos++; break; }
            if ((len & 0xC0) == 0xC0)
            {
                int ptr = ((len & 0x3F) << 8) | d[pos + 1];
                if (end < 0) end = pos + 2;
                pos = ptr;
                if (++jumps > 20) break;
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(d, pos + 1, len));
            pos += 1 + len;
        }
        return (string.Join(".", labels), end >= 0 ? end : pos);
    }

    internal static void Parse(byte[] d, string from, Collected c)
    {
        try
        {
            if (d.Length < 12) return;
            int U16(int p) => (d[p] << 8) | d[p + 1];
            int qd = U16(4);
            int rrCount = U16(6) + U16(8) + U16(10);
            int pos = 12;
            for (int i = 0; i < qd; i++) pos = ReadName(d, pos).Next + 4;
            for (int i = 0; i < rrCount; i++)
            {
                var (name, p) = ReadName(d, pos);
                int type = U16(p);
                int rdLen = U16(p + 8);
                int rd = p + 10;
                c.Records++;
                switch (type)
                {
                    case TypePtr:
                    {
                        string target = ReadName(d, rd).Name;
                        if (!c.Ptr.TryGetValue(name, out var set)) c.Ptr[name] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        set.Add(target);
                        c.Source.TryAdd(target, from);
                        break;
                    }
                    case TypeSrv:
                    {
                        int port = U16(rd + 4);
                        string target = ReadName(d, rd + 6).Name;
                        c.Srv[name] = (target, port);
                        c.Source.TryAdd(name, from);
                        break;
                    }
                    case TypeTxt:
                    {
                        var m = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        int q = rd;
                        while (q < rd + rdLen)
                        {
                            int l = d[q];
                            if (l > 0 && q + 1 + l <= d.Length)
                            {
                                string s = Encoding.UTF8.GetString(d, q + 1, l);
                                int eq = s.IndexOf('=');
                                if (eq > 0) m[s[..eq].ToLowerInvariant()] = s[(eq + 1)..];
                                else m[s.ToLowerInvariant()] = "";
                            }
                            q += 1 + l;
                        }
                        c.Txt[name] = m;
                        break;
                    }
                    case TypeA when rdLen == 4:
                        c.A[name] = $"{d[rd]}.{d[rd + 1]}.{d[rd + 2]}.{d[rd + 3]}";
                        c.OnAddress?.Invoke($"{name} is at {c.A[name]} (said by {from})");
                        break;
                }
                pos = rd + rdLen;
            }
        }
        catch
        {
            // A malformed or truncated packet: keep what was parsed.
        }
    }

    private static void Try(Action a)
    {
        try { a(); } catch { }
    }
}
