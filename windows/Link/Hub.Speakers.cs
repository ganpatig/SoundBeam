using System.Text.Json.Nodes;
using SoundBeam.Speakers;

namespace SoundBeam;

/// <summary>A speaker another device plays on, from its hello.</summary>
public sealed record PeerSpeakerState(IReadOnlyList<string> Ids, string Name, int Volume);

/// <summary>
/// Speakers, between your devices (identical on Android), over Wi-Fi only:
///   hello "sp": the speakers a device plays on, [{"i": [ids], "n": name, "v": volume}]
///   "spvol"  {"i", "v"}: set the volume of a speaker you play on (AirPlay speakers only listen to who plays)
///   "spwant" {"i", "id"}: stop playing on it, I'm taking it; answered by "ok" {"id"} at once, and by "spfreed"
///            {"id", "ok"} when the speaker is free
/// </summary>
public sealed partial class Hub : ISpeakerPeers
{
    SpeakerEngine? speakers;
    readonly Dictionary<string, (int Volume, double At)> sentVolumes = new();

    /// <summary>The speaker engine answers for this PC's speakers.</summary>
    public void Attach(SpeakerEngine engine)
    {
        speakers = engine;
        engine.Peers = this;
        engine.Changed += Say;
    }

    JsonArray SpeakersJson()
    {
        var a = new JsonArray();
        foreach (var x in speakers?.SpeakersHere ?? [])
            a.Add(new JsonObject { ["i"] = Ids(x.Ids), ["n"] = x.Name, ["v"] = x.Volume });
        return a;
    }

    static JsonArray Ids(IEnumerable<string> ids) => new(ids.Select(i => (JsonNode)JsonValue.Create(i)).ToArray());

    static List<PeerSpeakerState> ReadSpeakers(JsonObject m) =>
        (m["sp"] as JsonArray)?.OfType<JsonObject>().Take(16).Select(o => new PeerSpeakerState(
            ReadIds(o), (string?)o["n"] ?? "", Math.Clamp((int?)o["v"] ?? 0, 0, 100))).Where(x => x.Ids.Count > 0).ToList() ?? [];

    static List<string> ReadIds(JsonObject o) =>
        (o["i"] as JsonArray)?.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : "").Where(s => s.Length is > 0 and < 200).Take(16).ToList() ?? [];

    public PeerSpeaker? PlayingOn(IReadOnlyCollection<string> ids)
    {
        foreach (var p in peers.Values)
            if (p.Here && p.Speakers.FirstOrDefault(x => x.Ids.Any(ids.Contains)) is { } on)
                return new PeerSpeaker(p.Id, p.Name, on.Volume);
        return null;
    }

    /// <summary>The newest value goes out at most every 80 ms while a slider moves, and once more when it stops.</summary>
    public void SetVolume(string peerId, IReadOnlyCollection<string> ids, int volume)
    {
        string key = peerId + "|" + ids.First();
        lock (sentVolumes)
        {
            bool waiting = sentVolumes.ContainsKey(key);
            sentVolumes[key] = (volume, Now);
            if (waiting) return;
        }
        Task.Run(async () =>
        {
            int sent = -1;
            while (true)
            {
                int v;
                lock (sentVolumes)
                {
                    (v, double at) = sentVolumes[key];
                    if (v == sent && Now - at > 0.3)
                    {
                        sentVolumes.Remove(key);
                        break;
                    }
                }
                if (v != sent) Set(sent = v);
                await Task.Delay(80);
            }
            Set(sent); // UDP can lose the last one, and that's the one that counts

            void Set(int v) => link.Send(new JsonObject { ["type"] = "spvol", ["i"] = Ids(ids), ["v"] = v }, peerId);
        });
    }

    public async Task<bool> LetGo(string peerId, IReadOnlyCollection<string> ids)
    {
        var id = Guid.NewGuid().ToString("N")[..16];
        var a = new Answers();
        lock (gate) pending[id] = a;
        try
        {
            for (int i = 0; i < 4 && !a.Ok.Task.IsCompleted && !a.Done.Task.IsCompleted; i++)
            {
                link.Send(new JsonObject { ["type"] = "spwant", ["i"] = Ids(ids), ["id"] = id }, peerId);
                await Task.WhenAny(a.Ok.Task, a.Done.Task, Task.Delay(400));
            }
            if (a.Ok.Task.IsCompleted) await Task.WhenAny(a.Done.Task, Task.Delay(TimeSpan.FromSeconds(4)));
            return a.Done.Task is { IsCompleted: true, Result: "ok" };
        }
        finally { lock (gate) pending.Remove(id); }
    }

    void OnSpeakerMessage(string type, JsonObject m, Peer p, Via via)
    {
        if (via != Via.Wifi) return;
        switch (type)
        {
            case "spvol":
                speakers?.PeerSetsVolume(ReadIds(m), Math.Clamp((int?)m["v"] ?? 0, 0, 100));
                break;
            case "spwant":
                _ = OnSpeakerWanted(ReadIds(m), (string?)m["id"] ?? "", p);
                break;
            case "spfreed":
                Answers? a;
                lock (gate) pending.TryGetValue((string?)m["id"] ?? "", out a);
                a?.Done.TrySetResult((bool?)m["ok"] == true ? "ok" : "no");
                break;
        }
    }

    async Task OnSpeakerWanted(List<string> ids, string id, Peer p)
    {
        void Answer(string what) => link.Send(what == "ok" ? new JsonObject { ["type"] = "ok", ["id"] = id }
            : new JsonObject { ["type"] = "spfreed", ["id"] = id, ["ok"] = what == "free" }, p.Id);
        string? said;
        lock (handled)
        {
            if (handled.Count > 200) handled.Clear();
            if (!handled.TryGetValue("sp:" + id, out said)) handled["sp:" + id] = "ok";
        }
        // Asked again because the answer got lost: don't take another speaker, just answer again
        Answer(said ?? "ok");
        if (said != null) return;
        bool free = false;
        try { free = speakers != null && await speakers.PeerTakes(ids, p.Name); }
        catch (Exception e) { Log.Write("speakers: " + e); }
        lock (handled) handled["sp:" + id] = free ? "free" : "no";
        Answer(free ? "free" : "no");
        await Task.Delay(300);
        Answer(free ? "free" : "no"); // Wi-Fi may have lost the first
    }
}
