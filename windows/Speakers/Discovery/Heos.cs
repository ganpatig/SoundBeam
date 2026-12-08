using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace SoundBeam.Speakers.Discovery;

public sealed record HeosPlayer(long Pid, string Name, string Ip, string Model);

/// <summary>
/// HEOS CLI client (Denon / Marantz HEOS, Denon Home). Text commands over TCP port 1255, one JSON
/// response per line.
/// </summary>
public sealed class HeosClient : IDisposable
{
    public const int Port = 1255;

    private readonly TcpClient _tcp = new();
    private readonly object _gate = new();
    private StreamReader? _reader;
    private Stream? _out;

    public HeosClient(string host) => Host = host;

    public string Host { get; }

    public HeosClient Connect()
    {
        using var cts = new CancellationTokenSource(4000);
        try
        {
            _tcp.ConnectAsync(Host, Port, cts.Token).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new IOException("HEOS did not answer");
        }
        _tcp.ReceiveTimeout = 8000;
        NetworkStream s = _tcp.GetStream();
        _reader = new StreamReader(s, Encoding.UTF8);
        _out = s;
        return this;
    }

    /// <summary>Sends "heos://group/command?args" and returns the final JSON response.</summary>
    public JsonObject Command(string cmd)
    {
        lock (_gate)
        {
            _out!.Write(Encoding.UTF8.GetBytes($"heos://{cmd}\r\n"));
            _out.Flush();
            string name = cmd.Split('?')[0];
            while (true)
            {
                string line = _reader!.ReadLine() ?? throw new IOException("HEOS connection closed");
                JsonObject? json;
                try { json = JsonNode.Parse(line) as JsonObject; } catch { continue; }
                if (json?["heos"] is not JsonObject heos) continue;
                if (heos["command"]?.GetValue<string>() != name) continue;
                string message = heos["message"]?.GetValue<string>() ?? "";
                if (message.Contains("command under process")) continue;
                if (heos["result"]?.GetValue<string>() != "success")
                    throw new IOException($"HEOS {name} failed: {(message.Length > 0 ? message : "error")}");
                return json;
            }
        }
    }

    public List<HeosPlayer> Players()
    {
        var list = new List<HeosPlayer>();
        if (Command("player/get_players")["payload"] is not JsonArray arr) return list;
        foreach (JsonNode? n in arr)
        {
            if (n is not JsonObject p) continue;
            long pid = p["pid"] is JsonValue v && v.TryGetValue(out long l) ? l : 0;
            list.Add(new HeosPlayer(pid, Str(p, "name"), Str(p, "ip"), Str(p, "model")));
        }
        return list;
    }

    private static string Str(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue(out string? s) ? s : "";

    public void PlayStream(long pid, string url) => Command($"browse/play_stream?pid={pid}&url={url}");

    public void SetVolume(long pid, int level) => Command($"player/set_volume?pid={pid}&level={Math.Clamp(level, 0, 100)}");

    public void Stop(long pid) => Command($"player/set_play_state?pid={pid}&state=stop");

    public void Dispose()
    {
        try { _tcp.Dispose(); } catch { }
    }
}
