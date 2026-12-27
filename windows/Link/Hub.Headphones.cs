using System.Text.Json.Nodes;
using SoundBeam.Speakers;

namespace SoundBeam;

/// <summary>Moving headphones between your devices.</summary>
public sealed partial class Hub
{
    /// <summary>This PC's sound goes to network speakers: that's no reason for the headphones to come here.</summary>
    internal Func<bool> SoundOnSpeakers = () => SpeakerEngine.Current?.SoundOnSpeakers == true;

    // ------------------------------------------------------------------------------------------ by themselves

    /// <summary>Something plays here now, or nothing does.</summary>
    public void SetPlaying(bool on)
    {
        if (on == playing) return;
        playing = on;
        if (!on) stoppedAt = Now;
        Say();
    }

    /// <summary>A new play here: the headphones come, wherever they are.</summary>
    /// <param name="pressed">Someone pressed play, as Windows' media controls tell. Else an app just started to sound.</param>
    public void PlaybackStarted(bool pressed)
    {
        double now = Now;
        bool fresh = now - stoppedAt > 30 && !playing || double.IsNegativeInfinity(stoppedAt);
        startedAt = now;
        // While they're being given away the sound moves to this PC's speakers, which looks like a new start
        if (!s.Auto || lettingGo || moving is { Left: false } || !pressed && now < suppressUntil || SoundOnSpeakers()) return;
        if (Following is not { } h) return;
        if (h.Connected)
        {
            // Headphones that stay connected to two devices play the one that sends sound: have the other pause
            if (peers.Values.Any(p => p.Has(h.Mac))) _ = Bring(h.Mac, auto: true);
            return;
        }
        if (OwnerOf(h.Mac) != null)
        {
            Log.Write($"headphones: playing here, taking {h.Name}");
            _ = Bring(h.Mac, auto: true);
        }
        else if (s.AnnouncingHeadsets.Contains(h.Mac)) ListenFor(h.Mac);
        // Nobody has them, so they're most likely in their case: one try after a silence, that nobody sees
        else if (fresh)
        {
            ListenFor(h.Mac);
            _ = Bring(h.Mac, auto: true);
        }
    }

    /// <summary>Headphones that come out of their case say so over Bluetooth: heard while something plays here, they connect here.</summary>
    void ListenFor(string mac)
    {
        double from = startedAt;
        link.WatchFor([mac]);
        _ = Task.Delay(20_000).ContinueWith(_ => { if (startedAt == from) link.WatchFor([]); }, TaskScheduler.Default);
    }

    void OnHeadsetHeard(string mac)
    {
        link.WatchFor([]);
        bool added;
        lock (gate) added = s.AnnouncingHeadsets.Add(mac);
        if (added) s.Save(gate);
        if (s.Auto && playing && moving == null && !SoundOnSpeakers() && Find(mac) is { Connected: false } && OwnerOf(mac) == null) _ = Bring(mac, auto: true);
    }

    /// <summary>A call started or ended here. It takes the headphones, even from a device that plays.</summary>
    public void SetCall(bool on)
    {
        if (on == call) return;
        call = on;
        Say();
        if (on && s.Auto && Following is { } h && (!h.Connected || lettingGo)) _ = Bring(h.Mac, call: true);
    }

    // ------------------------------------------------------------------------------------------ bringing them here

    Headset? Find(string mac) => local.FirstOrDefault(h => h.Mac == mac);

    void Show(Move? m)
    {
        moving = m;
        Changed?.Invoke();
    }

    /// <summary>
    /// Connects headphones (or a Bluetooth speaker) here. The device that has them pauses and lets go first; if none
    /// answers, they connect anyway. True once they're connected here.
    /// </summary>
    /// <param name="auto">Not asked for by hand: a call on the other device keeps them there.</param>
    public async Task<bool> Bring(string mac, bool auto = false, bool call = false)
    {
        // A call, or someone who tapped: worth waiting for what's just going on
        if (!auto)
            for (int i = 0; i < 50 && moving is { Left: false }; i++) await Task.Delay(100);
        if (Find(mac) is not { } h || call && !this.call) return false;
        var owner = OwnerOf(mac);
        // Nobody has them and nobody asked: a try that nobody needs to see
        bool quiet = auto && (owner == null || h.Connected);
        lock (gate)
        {
            if (moving is { Left: false }) return false;
            moving = new Move(mac, owner != null ? $"Coming from {owner.Name}…" : "Connecting…", quiet);
        }
        Changed?.Invoke();
        UpdateListening();
        string id = Proto.NewRequestId();
        var answers = new Answers();
        Task ok = answers.Ok.Task;
        lock (gate) pending[id] = answers;

        async Task Ask(string? to, double seconds, double every, bool nearby)
        {
            for (double end = Now + seconds; Now < end && !ok.IsCompleted;)
            {
                var want = new JsonObject { ["type"] = "want", ["h"] = mac, ["id"] = id, ["auto"] = auto, ["call"] = call, ["connected"] = h.Connected };
                if (to != null) link.Send(want, to, nearby); else link.Tell(want, nearby);
                await Task.WhenAny(ok, Task.Delay(TimeSpan.FromSeconds(Math.Min(every, seconds))));
            }
        }

        // Once it has answered: until it has let go. False: it's on a call and keeps them.
        async Task<bool> LetsGo()
        {
            await Task.WhenAny(answers.Done.Task, Task.Delay(TimeSpan.FromSeconds(LetGoWithin)));
            if (answers.Done.Task is not { IsCompleted: true, Result: "busy" }) return true;
            Notify?.Invoke(new($"{owner?.Name ?? "Another device"} is on a call", $"{h.Name} stay there until it ends. Click to take them now.", null, () => _ = Bring(mac)));
            return false;
        }

        try
        {
            double until = 0; // an answer may still come until then, while it already tries to connect
            if (owner is { Here: false }) await Ask(owner.Id, AnswerNearby, 1.5, nearby: true);
            else if (owner != null)
            {
                await Ask(owner.Id, AnswerWithin, 0.4, nearby: false);
                if (!ok.IsCompleted)
                {
                    // It left the Wi-Fi without a word, or it's off. In the first case Bluetooth still reaches it.
                    Log.Write($"headphones: {owner.Name} doesn't answer on Wi-Fi");
                    Change(owner.Id, p => p with { Here = false, Speakers = [], Playing = false });
                    UpdateListening();
                    until = Now + AnswerNearby;
                    _ = Ask(owner.Id, AnswerNearby, 1.5, nearby: true);
                }
            }
            // Someone may have them without us knowing (they connected while the devices couldn't hear each other)
            else if (!peers.IsEmpty)
            {
                bool nearby = !quiet && peers.Values.Any(p => !p.Here);
                if (nearby) until = Now + AnswerNearby;
                await Ask(null, 0.25, 1, nearby);
            }
            bool asked = ok.IsCompleted;
            if (asked && !await LetsGo()) return h.Connected;
            if (h.Connected) return true;
            if (!quiet) Show(new Move(mac, "Connecting…", false));
            bool done = false;
            for (int i = 0, tries = quiet ? 1 : 3; !done; i++)
            {
                done = await phones.Connect(mac, i > 0);
                if (done || i + 1 < tries && (asked || !ok.IsCompleted)) continue;
                // It may have answered meanwhile, or still will: then it's worth trying again
                if (!asked && !ok.IsCompleted && Now < until) await Task.WhenAny(ok, Task.Delay(TimeSpan.FromSeconds(until - Now)));
                if (asked || !ok.IsCompleted) break;
                asked = true;
                if (!await LetsGo()) return false;
                i = -1;
            }
            ReadHeadphones();
            if (done) foreach (var p in peers.Values) if (p.Has(mac)) Change(p.Id, x => x with { Headsets = x.Headsets.Keys.ToDictionary(k => k, k => k != mac && x.Has(k)) });
            if (done && (owner != null || auto)) Notify?.Invoke(new(h.Name, "Now on this PC", true, null));
            else if (!done && quiet) Log.Write($"headphones: {h.Name} didn't answer (in their case?)");
            else if (!done) Notify?.Invoke(new($"Couldn't connect {h.Name}", h.Worn ? "Take them out of their case, then click to try again." : "Is it switched on? Click to try again.", false, () => _ = Bring(mac)));
            return done;
        }
        catch (Exception e)
        {
            Log.Write("headphones: " + e);
            return false;
        }
        finally
        {
            lock (gate) pending.Remove(id);
            Show(null);
            UpdateListening();
        }
    }

    // ------------------------------------------------------------------------------------------ letting go

    /// <summary>Disconnects them here. What played pauses first, so it doesn't carry on out loud.</summary>
    public async Task<bool> LetGo(string mac)
    {
        lettingGo = true;
        try
        {
            await phones.PauseMusic();
            bool ok = await phones.Disconnect(mac);
            ReadHeadphones();
            return ok;
        }
        finally
        {
            suppressUntil = Now + 3;
            lettingGo = false;
        }
    }

    async Task OnWant(JsonObject m, Peer p, Via via)
    {
        string mac = ((string?)m["h"] ?? "").ToUpperInvariant(), id = (string?)m["id"] ?? "";
        void Answer(string what)
        {
            lock (handled) handled[id] = what;
            link.Send(new JsonObject { ["type"] = what, ["h"] = mac, ["id"] = id }, p.Id, nearby: via == Via.Bluetooth);
        }
        string? said;
        lock (handled)
        {
            if (handled.Count > 200) handled.Clear();
            if (!handled.TryGetValue(id, out said)) handled[id] = "";
        }
        if (said != null)
        {
            if (said.Length > 0) Answer(said); // asked again: the answer got lost
            return;
        }
        Move? mine = null;
        try
        {
            if (Find(mac) is not { Connected: true } h)
            {
                if (m["to"] != null) Answer("released"); // it thinks they're here
                return;
            }
            bool byHand = (bool?)m["auto"] != true && (bool?)m["call"] != true;
            if (call && !byHand)
            {
                Answer("busy");
                return;
            }
            Answer("ok");
            if ((bool?)m["connected"] == true)
            {
                // They have them too: this PC only has to be silent
                suppressUntil = Now + 2;
                await phones.PauseMusic();
                Answer("released");
                Log.Write($"headphones: paused for {p.Name}");
                return;
            }
            Log.Write($"headphones: {h.Name} go to {p.Name}");
            Show(mine = new Move(mac, $"Going to {p.Name}…", false));
            bool let = await LetGo(mac);
            Answer("released");
            Show(mine = mine with { Left = true });
            for (int i = 0; i < 60 && let && moving == mine && peers.GetValueOrDefault(p.Id)?.Has(mac) != true; i++) await Task.Delay(200);
            if (peers.GetValueOrDefault(p.Id)?.Has(mac) == true)
                Notify?.Invoke(new(h.Name, $"Now on {p.Name}. Click to take them back.", true, () => _ = Bring(mac)));
        }
        catch (Exception e) { Log.Write("headphones: " + e); }
        finally { if (mine != null && ReferenceEquals(moving, mine)) Show(null); }
    }
}
