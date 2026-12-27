using SoundBeam.Speakers;

namespace SoundBeam;

public enum PlaceKind { Pc, Headphones, Display, Speaker, Tv, Phone }

/// <summary>Somewhere this PC's sound can play, as the list shows it. A finished picture: a change makes a new one.</summary>
/// <param name="Id">"pc:" Windows' output, "bt:" Bluetooth address, "net:" network speaker.</param>
public sealed record Place(string Id, string Name, PlaceKind Kind)
{
    /// <summary>This PC's sound plays there, or is about to.</summary>
    public bool On { get; init; }
    /// <summary>Connecting, or on its way from another device.</summary>
    public bool Busy { get; init; }
    /// <summary>The second line: what's going on there.</summary>
    public string? Note { get; init; }
    /// <summary>The note says what went wrong.</summary>
    public bool Problem { get; init; }
    /// <summary>Shown as a slider. Also for a speaker one of your other devices plays on.</summary>
    public int? Volume { get; init; }
    /// <summary>It can play together with others.</summary>
    public bool CanJoin { get; init; }
    /// <summary>One of your devices uses it: choosing it moves it here.</summary>
    public string? From { get; init; }
}

/// <summary>Everything the list shows, at one moment.</summary>
public sealed record Board(IReadOnlyList<Place> Places, string? Notice, bool Searching)
{
    public static readonly Board Empty = new([], null, false);
}

/// <summary>
/// The one list of places this PC's sound can play: its own outputs, your Bluetooth headphones and speakers, and the
/// speakers and TVs on the network. Choosing one is all it takes, whatever kind it is and whichever of your devices uses
/// it now; what played before goes on until the new place can be heard.
/// <para>
/// Windows draws finished <see cref="Board"/>s, made on another thread, and never waits for anything here: every method
/// returns at once.
/// </para>
/// </summary>
public sealed class Home : IDisposable
{
    readonly Settings s;
    readonly Hub hub;
    readonly SpeakerEngine speakers;
    readonly object gate = new();
    readonly System.Threading.Timer make, look;
    IReadOnlyList<Output> outputs = [];
    /// <summary>Volumes set here a moment ago, until Windows says them itself.</summary>
    readonly Dictionary<string, int> levels = new();
    string? going;
    bool open, disposed;

    public Home(Settings settings, Hub hub, SpeakerEngine speakers)
    {
        s = settings;
        this.hub = hub;
        this.speakers = speakers;
        make = new(_ => Make());
        look = new(_ => LookAtVolumes());
        hub.Changed += Redraw;
        speakers.Changed += Redraw;
        OutputsChanged();
    }

    public Board Board { get; private set; } = Board.Empty;
    /// <summary>A new picture to draw. Raised on another thread.</summary>
    public event Action<Board>? Changed;

    /// <summary>Several changes within a blink make one picture.</summary>
    void Redraw() { try { make.Change(20, Timeout.Infinite); } catch (ObjectDisposedException) { } }

    public void OutputsChanged() => Task.Run(() =>
    {
        try { outputs = Outputs.List(); } catch (Exception e) { Log.Write("outputs: " + e.Message); }
        Redraw();
    });

    void Make()
    {
        try
        {
            lock (gate)
            {
                if (disposed) return;
                var b = Draw(outputs, hub.Headsets, hub.Moving, hub.OwnerOf, speakers.List(), going, levels, speakers.Notice, speakers.Searching);
                if (Board.Notice == b.Notice && Board.Searching == b.Searching && Board.Places.SequenceEqual(b.Places)) return;
                Board = b;
            }
            Changed?.Invoke(Board);
        }
        catch (Exception e) { Log.Write("list: " + e); }
    }

    /// <summary>Puts the list together from what each part knows.</summary>
    internal static Board Draw(IReadOnlyList<Output> outputs, IReadOnlyList<Headset> headsets, Hub.Move? moving, Func<string, Peer?> ownerOf,
        IReadOnlyList<SpeakerView> net, string? going, IReadOnlyDictionary<string, int> levels, string? notice, bool searching)
    {
        var places = new List<Place>();
        bool away = net.Any(v => v.On && !v.IsPhone);
        int? Level(string output, bool on) => on && levels.TryGetValue(output, out int v) ? v : null;
        var own = outputs.Where(o => !headsets.Any(h => h.OutputId == o.Id)).ToList();
        foreach (var o in own.OrderBy(o => o.Kind).ThenBy(o => o.Name))
        {
            string id = "pc:" + o.Id;
            bool on = going == null ? !away && o.Default : going == id;
            // The built-in speakers are this PC; anything else has a name of its own
            bool pc = o.Kind == OutputKind.Speakers && own.Count(x => x.Kind == OutputKind.Speakers) == 1;
            places.Add(new Place(id, pc ? "This PC" : o.Name, o.Kind switch { OutputKind.Headphones => PlaceKind.Headphones, OutputKind.Display => PlaceKind.Display, _ => PlaceKind.Pc })
            {
                On = on, Volume = Level(o.Id, on),
            });
        }
        foreach (var h in headsets.OrderByDescending(h => h.Worn).ThenBy(h => h.Name))
        {
            // A speaker that's here over Wi-Fi too shows once, as that: it sounds better, and more of them can play together
            if (!h.Worn && !h.Connected && net.Any(v => SameDevice(h.Mac, v.Ids))) continue;
            string id = "bt:" + h.Mac;
            var move = moving is { Quiet: false } m && m.Mac == h.Mac ? m : null;
            bool on = going == null ? !away && h.Connected && outputs.Any(o => o.Default && o.Id == h.OutputId) : going == id;
            var owner = h.Connected ? null : ownerOf(h.Mac);
            places.Add(new Place(id, h.Name, h.Worn ? PlaceKind.Headphones : PlaceKind.Speaker)
            {
                On = on, Busy = move != null || going == id, Volume = h.OutputId != null ? Level(h.OutputId, on) : null, From = owner?.Name,
                Note = move?.Text ?? (going == id ? "Connecting…" : owner != null ? $"On {owner.Name}" : h.Worn ? h.Connected ? on ? null : "Connected" : null : "Bluetooth"),
            });
        }
        foreach (var v in net)
        {
            bool on = v.On && going == null, wait = on && v.State is SpeakerState.Connecting or SpeakerState.Reconnecting or SpeakerState.NeedsPin;
            places.Add(new Place(v.Id, v.Name, v.IsPhone ? PlaceKind.Phone : v.IsTv ? PlaceKind.Tv : PlaceKind.Speaker)
            {
                On = on, Busy = wait, Volume = v.HasVolume && (on || !v.On) ? v.Volume : null, CanJoin = true, From = v.PeerName,
                Problem = v.Problem != null && !v.On,
                Note = on && v.State == SpeakerState.NeedsPin ? "Type the code it shows"
                    : on && v.State == SpeakerState.Reconnecting ? "Reconnecting…"
                    : wait ? "Connecting…"
                    : v.Problem ?? (v.PeerName != null ? $"{v.PeerName} plays here" : v.Doing is { } d ? $"Playing {d}" : null),
            });
        }
        // A film's picture waits for this PC's own headphones, but it can't for a friend's
        if (notice == null && !away && net.Any(v => v.On && v.IsPhone && v.State == SpeakerState.Playing)
            && !headsets.Any(h => h.Connected && outputs.Any(o => o.Default && o.Id == h.OutputId))) notice = WearSomeToo;
        return new Board(places, notice, searching);
    }

    internal const string WearSomeToo = "Does your friend wear Bluetooth headphones? Then use some here too, and the picture waits for both.";

    /// <summary>A speaker's Bluetooth and Wi-Fi addresses are neighbours: all but the last two digits are the same.</summary>
    internal static bool SameDevice(string mac, IEnumerable<string> ids) =>
        ids.Any(i => new string(i.Where(char.IsAsciiHexDigit).ToArray()).Contains(mac[..10], StringComparison.OrdinalIgnoreCase));

    // ------------------------------------------------------------------------------------------ while the list is open

    /// <summary>The list is on screen: look for speakers, ask the other devices, and follow every volume.</summary>
    public void Open(bool on)
    {
        if (on == open) return;
        open = on;
        speakers.Watch(on);
        hub.Watch(on);
        if (on)
        {
            OutputsChanged();
            speakers.SearchIfOld();
        }
        try { look.Change(on ? 0 : Timeout.Infinite, on ? 250 : Timeout.Infinite); } catch (ObjectDisposedException) { }
    }

    /// <summary>The volume keys and other apps change Windows' volume too.</summary>
    void LookAtVolumes()
    {
        string? id = outputs.FirstOrDefault(o => o.Default)?.Id;
        if (id == null || Outputs.Volume(id) is not { } v) return;
        lock (gate)
        {
            if (Environment.TickCount64 - setAt < 600 || levels.TryGetValue(id, out int old) && old == v) return;
            levels[id] = v;
        }
        Redraw();
    }

    long setAt = long.MinValue / 2;

    public void SetVolume(string id, int volume)
    {
        if (id.StartsWith("pc:") || id.StartsWith("bt:"))
        {
            string? o = id.StartsWith("pc:") ? id[3..] : hub.Headsets.FirstOrDefault(h => h.Mac == id[3..])?.OutputId;
            if (o == null) return;
            bool waiting;
            lock (gate)
            {
                waiting = levels.TryGetValue(o, out int was) && was == volume;
                levels[o] = volume;
                setAt = Environment.TickCount64;
            }
            if (!waiting) Task.Run(() => { int v; lock (gate) v = levels[o]; Outputs.SetVolume(o, v); });
        }
        else Task.Run(() => speakers.SetVolume(id, volume));
    }

    // ------------------------------------------------------------------------------------------ choosing

    /// <summary>Plays there, and only there.</summary>
    public void Play(string id) => Task.Run(async () =>
    {
        try
        {
            if (!id.StartsWith("pc:") && !id.StartsWith("bt:"))
            {
                going = null;
                speakers.Play(id);
                return;
            }
            going = id;
            Redraw();
            string? output = id[3..];
            if (id.StartsWith("bt:"))
            {
                string mac = output;
                bool on = hub.Headsets.Any(h => h.Mac == mac && h.Connected) || await hub.Bring(mac);
                output = on ? hub.Headsets.FirstOrDefault(h => h.Mac == mac)?.OutputId : null;
                // Changed their mind, or it didn't connect: the sound stays where it is
                if (going != id || output == null) return;
            }
            Outputs.MakeDefault(output);
            outputs = Outputs.List();
            if (speakers.Playing) speakers.PlayHere();
        }
        catch (Exception e) { Log.Write("play: " + e); }
        finally
        {
            if (going == id) going = null;
            OutputsChanged();
        }
    });

    /// <summary>Plays there too, or no longer there.</summary>
    public void Toggle(string id) => Task.Run(() =>
    {
        going = null;
        if (Board.Places.FirstOrDefault(p => p.Id == id) is { On: true }) speakers.Remove(id);
        else speakers.Add(id);
    });

    /// <summary>Lets go of headphones or a Bluetooth speaker here.</summary>
    public void Disconnect(string id) => Task.Run(() => hub.LetGo(id[3..]));

    public void Dispose()
    {
        lock (gate) disposed = true;
        make.Dispose();
        look.Dispose();
    }
}
