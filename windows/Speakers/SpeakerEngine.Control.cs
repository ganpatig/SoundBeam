using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers;

/// <summary>A paired device that plays on a speaker, and the volume it has there.</summary>
public sealed record PeerSpeaker(string PeerId, string PeerName, int Volume);

/// <summary>A speaker this PC plays on, as your other devices hear of it. <see cref="Ids"/> are the same on every device.</summary>
public sealed record SpeakerHere(IReadOnlyList<string> Ids, string Name, int Volume);

/// <summary>Your other devices with SoundBeam (paired with the same code), as far as speakers go.</summary>
public interface ISpeakerPeers
{
    /// <summary>The device that plays on the speaker with one of these ids right now.</summary>
    PeerSpeaker? PlayingOn(IReadOnlyCollection<string> ids);
    void SetVolume(string peerId, IReadOnlyCollection<string> ids, int volume);
    /// <summary>Asks the device to stop playing there. False if it didn't answer in time.</summary>
    Task<bool> LetGo(string peerId, IReadOnlyCollection<string> ids);
}

/// <summary>
/// Who controls a speaker. Its own volume is the one that counts, whoever changes it: this PC (slider, Windows' volume
/// keys), the speaker's buttons, its own app, or another of your devices. And like AirPlay, a speaker plays for one
/// device at a time: the list shows which one, its volume can be changed from here too, and playing on it here moves it
/// here.
/// </summary>
public sealed partial class SpeakerEngine
{
    /// <summary>How far one press of a speaker's volume button moves it.</summary>
    const int Step = 5;

    public ISpeakerPeers? Peers { get; set; }

    readonly Dictionary<string, SpeakerWatch> watches = new();
    int watching;
    /// <summary>Volumes set on another device's speaker a moment ago, until that device says them itself.</summary>
    readonly Dictionary<string, (int Volume, double At)> asked = new();
    /// <summary>The volume each speaker had before it was muted.</summary>
    readonly Dictionary<string, int> beforeMute = new();

    // ------------------------------------------------------------------------------------------ the speaker's own volume

    /// <summary>A playing speaker says its volume (when it starts, or changed by someone else). It isn't sent back.</summary>
    void OnVolumeReported(NetOutput o)
    {
        lock (gate)
        {
            // While the microphone times the speakers, they're turned up for a moment: not a choice to keep.
            if (syncing || live.Values.FirstOrDefault(v => ReferenceEquals(v.Output, o)) is not { } x) return;
            Ss.Volumes[x.Id] = o.Volume;
        }
        SaveSoon();
        ShowMaster();
        Raise();
    }

    /// <summary>An AirPlay speaker's buttons or remote. AirPlay speakers ask the sender to change their volume.</summary>
    void OnRemote(NetOutput o, RemoteAction action, int volume)
    {
        string? id;
        int now;
        lock (gate)
        {
            id = live.Values.FirstOrDefault(v => ReferenceEquals(v.Output, o))?.Id;
            if (id == null) return;
            now = VolumeFor(id);
        }
        switch (action)
        {
            case RemoteAction.VolumeUp: SetVolume(id, now + Step); break;
            case RemoteAction.VolumeDown: SetVolume(id, now - Step); break;
            // The speaker says what it changed to (its buttons, its app), or answers what this PC just sent it
            case RemoteAction.SetVolume: o.ReportVolume(volume); break;
            case RemoteAction.ToggleMute: ToggleMute([id]); break;
            default: _ = Media.Command(action); break;
        }
    }

    // ------------------------------------------------------------------------------------------ speakers this PC isn't playing on

    /// <summary>
    /// The list is on screen (or gone again): show the volume of the speakers this PC isn't playing on, as they are now,
    /// and let them be changed. Counted, since the pop-up and the window can both show the list.
    /// </summary>
    public void Watch(bool on)
    {
        lock (gate)
        {
            watching = Math.Max(0, watching + (on ? 1 : -1));
            if (on) order = new(Ss.Used);
        }
        UpdateWatches();
    }

    void UpdateWatches()
    {
        var gone = new List<SpeakerWatch>();
        lock (gate)
        {
            foreach (var (id, w) in watches.ToList())
            {
                var g = groups.FirstOrDefault(x => x.Id == id);
                if (watching > 0 && g != null && !live.ContainsKey(id) && w.Watches(g)) continue;
                watches.Remove(id);
                gone.Add(w);
            }
            if (watching > 0)
                foreach (var g in groups)
                    if (!live.ContainsKey(g.Id) && !watches.ContainsKey(g.Id) && SpeakerWatch.For(g, Raise) is { } w) watches[g.Id] = w;
        }
        foreach (var w in gone) w.Dispose();
    }

    /// <summary>The ids a speaker is known by on every device (lock held).</summary>
    List<string> IdsOf(string id)
    {
        var ids = groups.FirstOrDefault(g => g.Id == id)?.Options.Select(o => o.Id).ToList() ?? [];
        if (live.TryGetValue(id, out var x) && !ids.Contains(x.Device.Id)) ids.Add(x.Device.Id);
        return ids;
    }

    /// <summary>What the list says about a speaker this PC isn't playing on: its volume, which of your devices plays there,
    /// and what it plays (lock held).</summary>
    (int? Volume, string? Peer, string? Doing) ElsewhereFor(string id)
    {
        var ids = IdsOf(id);
        var peer = ids.Count > 0 ? Peers?.PlayingOn(ids) : null;
        var w = watches.GetValueOrDefault(id);
        int? volume = w?.Volume ?? peer?.Volume;
        if (w?.Volume == null && asked.TryGetValue(id, out var a))
        {
            if (Now - a.At < 4) volume = a.Volume; else asked.Remove(id);
        }
        return (volume, peer?.PeerName, w?.Doing is { Length: > 0 } d ? d : null);
    }

    /// <summary>Changes the volume of a speaker this PC isn't playing on. False if there's no way to.</summary>
    bool SetVolumeElsewhere(string id, int v)
    {
        SpeakerWatch? w;
        PeerSpeaker? peer = null;
        List<string> ids;
        lock (gate)
        {
            if (live.ContainsKey(id)) return false;
            w = watches.GetValueOrDefault(id);
            ids = IdsOf(id);
            if (w?.Volume == null)
            {
                w = null;
                peer = ids.Count > 0 ? Peers?.PlayingOn(ids) : null;
                if (peer == null) return false;
                asked[id] = (v, Now);
            }
        }
        if (w != null) w.Set(v);
        else Peers!.SetVolume(peer!.PeerId, ids, v);
        return true;
    }

    // ------------------------------------------------------------------------------------------ moving speakers between devices

    /// <summary>The speakers this PC plays on, for your other devices.</summary>
    public IReadOnlyList<SpeakerHere> SpeakersHere
    {
        get
        {
            lock (gate)
                return session == null ? [] : live.Values
                    .Where(x => !x.IsPhone && !leaving.ContainsKey(x.Id) && x.State is SpeakerState.Playing or SpeakerState.Connecting)
                    .Select(x => new SpeakerHere(IdsOf(x.Id), NameFor(x.Id), VolumeFor(x.Id))).ToList();
        }
    }

    string? LiveIdOf(IReadOnlyCollection<string> ids)
    {
        lock (gate) return session == null ? null : live.Keys.FirstOrDefault(id => IdsOf(id).Any(ids.Contains));
    }

    /// <summary>Another of your devices changes the volume of a speaker this PC plays on.</summary>
    public void PeerSetsVolume(IReadOnlyCollection<string> ids, int volume)
    {
        if (LiveIdOf(ids) is { } id) SetVolume(id, volume);
    }

    /// <summary>
    /// Another of your devices takes a speaker: this PC stops playing on it and leaves it off. When it was the last one,
    /// the music here pauses instead of carrying on out of this PC. Returns when the speaker is free, so the two
    /// connections never meet; false if this PC wasn't playing on it.
    /// </summary>
    public async Task<bool> PeerTakes(IReadOnlyCollection<string> ids, string deviceName)
    {
        if (LiveIdOf(ids) is not { } id) return false;
        string name;
        bool last;
        Task free;
        lock (gate)
        {
            name = NameFor(id);
            last = live.Values.All(x => x.IsPhone || x.Id == id);
            if (last) pausing = true;
            free = Drop(id);
        }
        Log.Write($"speakers: {deviceName} takes {name}");
        SaveSoon();
        if (last)
        {
            string why = $"{name} now plays from {deviceName}. Your music here is paused.";
            Notice = why;
            _ = PauseThenStop(why);
        }
        else UpdateQuiet();
        Raise();
        await Task.WhenAny(free, Task.Delay(TimeSpan.FromSeconds(3)));
        return true;
    }

    /// <summary>Done when the music on this PC has paused.</summary>
    async Task PauseMusic()
    {
        try { await (parts.PauseMusic?.Invoke() ?? pauser.PauseForGood()); }
        catch (Exception e) { Log.Write("speakers: pause: " + e.Message); }
    }

    async Task PauseThenStop(string why)
    {
        await PauseMusic();
        bool over;
        lock (gate)
        {
            pausing = false;
            over = coming.Count == 0 && live.Values.All(x => x.IsPhone); // else a speaker was chosen here meanwhile
        }
        if (over) await Stop(why, wait: false);
        else
        {
            UpdateQuiet();
            Raise();
        }
    }

    /// <summary>
    /// This PC goes to sleep or shuts down: the music pauses, the speakers are told and free for your other devices, and
    /// the PC gets its own volume back. Nothing starts by itself when it wakes, and no speaker is taken from whoever uses
    /// it by then. Returns when that's done; Windows waits about two seconds.
    /// </summary>
    public void PcSleeps()
    {
        List<Task> first;
        lock (gate)
        {
            if (session == null || (live.Count == 0 && chosen.Count == 0)) return;
            pausing = true; // this PC stays silent until its music has paused
            first = chosen.Keys.Union(live.Keys).ToList().Select(Drop).ToList();
        }
        Log.Write("speakers: this PC goes to sleep");
        first.Add(PauseMusic());
        Task.WaitAll([.. first], TimeSpan.FromSeconds(1));
        Stop(null, wait: true);
    }

    /// <summary>The device of yours that plays on the speaker now, if any.</summary>
    string? PeerOn(string id)
    {
        lock (gate) return IdsOf(id) is { Count: > 0 } ids ? Peers?.PlayingOn(ids)?.PeerName : null;
    }

    /// <summary>Has the device of yours that plays on a speaker stop there first, so the two don't fight over it.</summary>
    async Task TakeFromPeer(string id)
    {
        List<string> ids;
        PeerSpeaker? peer;
        lock (gate)
        {
            ids = IdsOf(id);
            peer = ids.Count > 0 ? Peers?.PlayingOn(ids) : null;
        }
        if (peer == null) return;
        bool left = await Peers!.LetGo(peer.PeerId, ids);
        // Without an answer the speaker still comes here: it plays for whoever asks last.
        Log.Write($"speakers: taking {NameFor(id)} from {peer.PeerName}" + (left ? "" : " (it didn't answer)"));
    }

    // ------------------------------------------------------------------------------------------ taken over by something else

    /// <summary>
    /// A speaker that dropped out: is something else playing on it now (an iPhone, the Sonos app)? Then it was taken
    /// over, as AirPlay speakers are, and reconnecting would only steal it back.
    /// </summary>
    void CheckTakenOver(Speaker x, double droppedAt)
    {
        string id = x.Id;
        UpnpRenderer? r;
        lock (gate) r = TwinOf(x.Device);
        Task.Run(async () =>
        {
            await Task.Delay(1500); // the speaker needs a moment to show the end of one and the start of the other
            string? by = PeerOn(id);
            if (by == null && r != null)
                try
                {
                    var (state, uri) = Upnp.Playing(r);
                    if (state is "PLAYING" or "TRANSITIONING" && !IsOurs(uri) && uri != x.OurUri) by = "Another device";
                }
                catch (IOException) { }
            if (by == null) return;
            lock (gate)
            {
                if (x.State != SpeakerState.Reconnecting || x.DownSince != droppedAt || x.Attempting || !ReferenceEquals(live.GetValueOrDefault(id), x)) return;
                Drop(id);
            }
            AfterEnded(NameFor(id), $"{by} plays on it now");
            UpdateQuiet();
            Raise();
        });
    }

    bool IsOurs(string uri)
    {
        lock (gate) return session is { } n && uri.Contains(n.Key, StringComparison.Ordinal);
    }

    /// <summary>
    /// A speaker was stopped or taken over on purpose. When no other speaker plays, the music here pauses (as an
    /// iPhone's does when its speaker is taken) instead of carrying on out of this PC.
    /// </summary>
    void AfterEnded(string name, string why)
    {
        lock (gate)
        {
            if (session == null) return;
            if (live.Values.Any(v => !v.IsPhone) || coming.Count > 0)
            {
                Notice = $"{name}: {why}.";
                return;
            }
        }
        _ = PauseThenStop($"{name}: {why}. Your music here is paused.");
    }

    /// <summary>The same speaker's UPnP side, which can say its volume and what plays on it (lock held).</summary>
    UpnpRenderer? TwinOf(NetDevice d) =>
        d.Renderer ?? groups.FirstOrDefault(g => g.Options.Any(o => o.Id == d.Id))?.Options
            .Select(o => o.Renderer).FirstOrDefault(r => r?.RenderingControlUrl != null);

    /// <summary>What an AirPlay session of ours looks like to the speaker, to tell it from someone else's later.</summary>
    void NoteOurUri(Speaker x, NetOutput o)
    {
        if (o is not AirPlayOutput) return;
        UpnpRenderer? r;
        lock (gate) r = TwinOf(x.Device);
        if (r == null) return;
        Task.Run(async () =>
        {
            await Task.Delay(4000);
            try
            {
                var (_, uri) = Upnp.Playing(r);
                lock (gate) if (ReferenceEquals(x.Output, o)) x.OurUri = uri;
            }
            catch (IOException) { }
        });
    }
}
