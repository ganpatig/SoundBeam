using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SoundBeam.Speakers.AirPlay;

/// <summary>What an AirPlay speaker asks of this PC when someone uses its buttons, its remote or its own app.</summary>
public enum RemoteAction { VolumeUp, VolumeDown, SetVolume, ToggleMute, PlayPause, Play, Pause, Stop, Next, Previous }

/// <summary>
/// The way back from an AirPlay speaker (DACP, Apple's remote control protocol). A volume button on a HomePod, a Sonos
/// or an AV receiver doesn't change anything by itself: the speaker asks the device it plays from, which then sends the
/// new volume. It finds this PC as "iTunes_Ctrl_" + the DACP-ID of the AirPlay session.
/// <para>
/// Only the speaker of a running session is listened to: a request has to come from its address and carry the random
/// Active-Remote number that session was started with.
/// </para>
/// </summary>
public sealed class RemoteControl : IDisposable
{
    /// <summary>A speaker keeps one connection open; more at once isn't a speaker.</summary>
    private const int MaxConnections = 8;

    private readonly Func<IPAddress, string, AirPlayOutput?> _find;
    private readonly Action<AirPlayOutput, RemoteAction, int> _act;
    private readonly Action<string> _log;
    private readonly TcpListener _listener;
    private readonly string _dacpId;
    private readonly Dictionary<IPAddress, IDisposable?> _announced = new();
    private int _connections;
    private volatile bool _running = true;

    /// <param name="find">The session a speaker's address and Active-Remote number belong to; null: refused.</param>
    /// <param name="act">Does what the speaker asks; the number is the volume for <see cref="RemoteAction.SetVolume"/>.</param>
    /// <param name="bind">Every network, or only this PC (tests).</param>
    public RemoteControl(string dacpId, Func<IPAddress, string, AirPlayOutput?> find, Action<AirPlayOutput, RemoteAction, int> act,
        Action<string> log, IPAddress? bind = null)
    {
        _dacpId = dacpId;
        _find = find;
        _act = act;
        _log = log;
        _listener = new TcpListener(bind ?? IPAddress.Any, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        new Thread(Accept) { IsBackground = true, Name = "AirPlay remote control" }.Start();
    }

    /// <summary>
    /// Lets speakers find this PC on the network it has <paramref name="local"/> on (the speaker's), and nowhere else, such
    /// as on a VPN.
    /// </summary>
    public void Announce(IPAddress local)
    {
        lock (_announced)
        {
            if (!_running || _announced.ContainsKey(local)) return;
            _announced[local] = DnsSd.Publish("iTunes_Ctrl_" + _dacpId, "_dacp._tcp", Port, [("txtvers", "1"), ("Ver", "131073"), ("DbId", _dacpId)], _log, local);
        }
    }

    public int Port { get; }

    private void Accept()
    {
        while (_running)
        {
            Socket s;
            try { s = _listener.AcceptSocket(); }
            catch { if (!_running) return; continue; }
            if (Interlocked.Increment(ref _connections) > MaxConnections)
            {
                Interlocked.Decrement(ref _connections);
                s.Dispose();
                continue;
            }
            new Thread(() => { try { Serve(s); } finally { Interlocked.Decrement(ref _connections); } })
                { IsBackground = true, Name = "AirPlay remote control client" }.Start();
        }
    }

    private void Serve(Socket sock)
    {
        try
        {
            sock.ReceiveTimeout = 60_000; // speakers keep the connection for the next button press
            sock.SendTimeout = 5_000;
            IPAddress from = ((IPEndPoint)sock.RemoteEndPoint!).Address;
            if (from.IsIPv4MappedToIPv6) from = from.MapToIPv4();
            using var stream = new NetworkStream(sock, ownsSocket: true);
            while (_running && ReadHead(stream) is { } head)
            {
                string[] lines = head.Split('\n', StringSplitOptions.TrimEntries);
                string[] request = lines[0].Split(' ');
                string? remote = lines.Skip(1).Select(l => l.Split(':', 2)).FirstOrDefault(h => h.Length == 2
                    && h[0].Trim().Equals("Active-Remote", StringComparison.OrdinalIgnoreCase))?[1].Trim();
                byte[] answer = request.Length < 2 || remote == null || _find(from, remote) is not { } output
                    ? Answer("403 Forbidden") : Do(output, request[1]);
                stream.Write(answer);
                if (request.Length < 2 || remote == null) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private byte[] Do(AirPlayOutput o, string target)
    {
        if (Parse(target) is not { } c)
        {
            // "getproperty?properties=dmcp.volume": a speaker that shows this PC's volume
            return target.StartsWith("/ctrl-int/1/getproperty", StringComparison.Ordinal) && target.Contains("dmcp.volume", StringComparison.Ordinal)
                ? Answer("200 OK", VolumeProperty(o.Volume)) : Answer("501 Not Implemented");
        }
        _log($"{o.Device.Name}: its remote: {c.Action}{(c.Action == RemoteAction.SetVolume ? " " + c.Volume : "")}");
        _act(o, c.Action, c.Volume);
        return Answer("204 No Content");
    }

    /// <summary>The command in a request such as "/ctrl-int/1/volumeup", with its volume if it sets one.</summary>
    public static (RemoteAction Action, int Volume)? Parse(string target)
    {
        const string prefix = "/ctrl-int/1/";
        if (!target.StartsWith(prefix, StringComparison.Ordinal)) return null;
        string[] parts = target[prefix.Length..].Split('?', 2);
        switch (parts[0])
        {
            case "volumeup": return (RemoteAction.VolumeUp, 0);
            case "volumedown": return (RemoteAction.VolumeDown, 0);
            case "mutetoggle": return (RemoteAction.ToggleMute, 0);
            case "playpause": return (RemoteAction.PlayPause, 0);
            case "play" or "playresume": return (RemoteAction.Play, 0);
            case "pause": return (RemoteAction.Pause, 0);
            case "stop": return (RemoteAction.Stop, 0);
            case "nextitem": return (RemoteAction.Next, 0);
            case "previtem": return (RemoteAction.Previous, 0);
            case "setproperty" when parts.Length == 2:
                foreach (string pair in parts[1].Split('&'))
                {
                    string[] kv = pair.Split('=', 2);
                    if (kv.Length != 2 || !double.TryParse(Uri.UnescapeDataString(kv[1]), NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                        || !double.IsFinite(v)) continue;
                    switch (kv[0])
                    {
                        case "dmcp.volume": return (RemoteAction.SetVolume, (int)Math.Round(Math.Clamp(v, 0, 100)));
                        case "dmcp.device-volume": return (RemoteAction.SetVolume, FromDb(v)); // AirPlay's scale, in dB
                    }
                }
                return null;
            default: return null;
        }
    }

    /// <summary>AirPlay's volume in dB (-30 to 0; -144 is mute) as 0-100.</summary>
    public static int FromDb(double db) => db <= -144 ? 0 : (int)Math.Round(Math.Clamp((db + 30) / 30 * 100, 0, 100));

    /// <summary>DMAP "cmgt": status 200 and the volume.</summary>
    internal static byte[] VolumeProperty(int volume)
    {
        byte[] Tag(string name, int v) => [.. Encoding.ASCII.GetBytes(name), 0, 0, 0, 4, (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v];
        byte[] body = [.. Tag("mstt", 200), .. Tag("cmvo", volume)];
        return [.. "cmgt"u8, 0, 0, 0, (byte)body.Length, .. body];
    }

    private static byte[] Answer(string status, byte[]? body = null)
    {
        string head = $"HTTP/1.1 {status}\r\nDAAP-Server: SoundBeam\r\n"
            + (body != null ? "Content-Type: application/x-dmap-tagged\r\n" : "") + $"Content-Length: {body?.Length ?? 0}\r\n\r\n";
        return [.. Encoding.ASCII.GetBytes(head), .. body ?? []];
    }

    /// <summary>One request up to its empty line (no body is ever needed); null when the connection ends or sends too much.</summary>
    private static string? ReadHead(Stream s)
    {
        var sb = new StringBuilder();
        int line = 0; // characters in the current line, its line break left out
        while (sb.Length < 4096)
        {
            int c = s.ReadByte();
            if (c < 0) return null;
            sb.Append((char)c);
            if (c == '\n')
            {
                if (line == 0 && sb.ToString().Trim().Length > 0) return sb.ToString().Trim();
                line = 0;
            }
            else if (c != '\r') line++;
        }
        return null;
    }

    public void Dispose()
    {
        _running = false;
        lock (_announced)
        {
            foreach (var a in _announced.Values) a?.Dispose();
            _announced.Clear();
        }
        try { _listener.Stop(); } catch { }
    }
}
