using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoundBeam.Speakers;

namespace SoundBeam;

/// <summary>One way to reach a speaker ("AirPlay 2", "Sonos"), for the connection picker.</summary>
public sealed record WayItem(string Id, string Title);

/// <summary>A speaker in the pop-up and the window. Updated in place, so a slider being dragged isn't rebuilt under the mouse.</summary>
public sealed class SpeakerRow(SpeakerEngine engine, string id) : INotifyPropertyChanged
{
    public string Id { get; } = id;
    string name = "", detail = "", glyph = "", via = "";
    bool on, expanded;
    int volume, delay;
    IReadOnlyList<WayItem> ways = [];

    public string Name { get => name; private set => Set(ref name, value); }
    public string Detail { get => detail; private set => Set(ref detail, value); }
    public string Glyph { get => glyph; private set => Set(ref glyph, value); }
    public Visibility VolumeVisibility => on ? Visibility.Visible : Visibility.Collapsed;

    public bool On
    {
        get => on;
        set
        {
            if (on == value) return;
            on = value;
            Changed(); Changed(nameof(VolumeVisibility));
            engine.SetOn(Id, value);
        }
    }

    public int Volume
    {
        get => volume;
        set
        {
            value = Math.Clamp(value, 0, 100);
            if (volume == value) return;
            volume = value;
            Changed();
            engine.SetVolume(Id, value);
        }
    }

    /// <summary>The ways SoundBeam can reach this speaker; a choice only when there's more than one.</summary>
    public IReadOnlyList<WayItem> Ways => ways;
    public bool CanChooseWay => ways.Count > 1;
    public Visibility WaysVisibility => ways.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility NoWaysVisibility => ways.Count > 0 ? Visibility.Collapsed : Visibility.Visible;

    public string Via
    {
        get => via;
        set
        {
            // A picker whose list just changed sends null: that isn't a choice.
            if (string.IsNullOrEmpty(value) || value == via) return;
            via = value;
            Changed();
            engine.SetVia(Id, value);
        }
    }

    /// <summary>Holds this speaker back, to line it up with speakers that play later.</summary>
    public int Delay
    {
        get => delay;
        set
        {
            value = Math.Clamp(value, 0, 8000);
            if (delay == value) return;
            delay = value;
            Changed(); Changed(nameof(DelayText));
            engine.SetDelay(Id, value);
        }
    }
    public string DelayText => delay < 1 ? "No delay" : $"{delay / 1000.0:0.00} s";

    /// <summary>The connection and delay settings are open (in the window).</summary>
    public bool Expanded
    {
        get => expanded;
        set { if (Set(ref expanded, value)) { Changed(nameof(OptionsVisibility)); Changed(nameof(Chevron)); } }
    }
    public Visibility OptionsVisibility => expanded ? Visibility.Visible : Visibility.Collapsed;
    public string Chevron => expanded ? "" : "";

    public void Update(SpeakerView v, bool playing)
    {
        Name = v.Name;
        Glyph = v.IsPhone ? "" : v.IsTv ? "" : "";
        Detail = Describe(v, playing);
        if (on != v.On) { on = v.On; Changed(nameof(On)); Changed(nameof(VolumeVisibility)); }
        if (volume != v.Volume) { volume = v.Volume; Changed(nameof(Volume)); }
        var w = v.Ways.Select(x => new WayItem(x.Id, x.Title)).ToList();
        bool newWays = !w.SequenceEqual(ways);
        if (newWays)
        {
            ways = w;
            Changed(nameof(Ways)); Changed(nameof(CanChooseWay)); Changed(nameof(WaysVisibility)); Changed(nameof(NoWaysVisibility));
        }
        // Also after new ways: the picker shows its choice again once its items are back.
        if (newWays || via != v.ViaId) { via = v.ViaId; Changed(nameof(Via)); }
        if (delay != v.DelayMs) { delay = v.DelayMs; Changed(nameof(Delay)); Changed(nameof(DelayText)); }
    }

    static string Describe(SpeakerView v, bool playing)
    {
        string kind = v.IsPhone ? "Friend's phone" : v.Kind;
        string? state = v.State switch
        {
            SpeakerState.Connecting => "Connecting…",
            SpeakerState.Playing => "Playing",
            SpeakerState.Reconnecting => "Reconnecting" + (v.Problem != null ? $": {v.Problem}" : "…"),
            SpeakerState.NeedsPin => v.Problem,
            SpeakerState.Failed => "Couldn't play" + (v.Problem != null ? $": {v.Problem}" : ""),
            _ => v.On && !v.Found ? v.Problem : null,
        };
        return state == null ? kind : kind.Length == 0 ? state : $"{kind} · {state}";
    }

    /// <summary>Brings <paramref name="rows"/> in line with the speakers found, keeping the rows that stay.</summary>
    public static IReadOnlyList<SpeakerView> Sync(ObservableCollection<SpeakerRow> rows, SpeakerEngine engine)
    {
        var list = engine.List();
        bool playing = engine.Playing;
        for (int i = rows.Count - 1; i >= 0; i--)
            if (!list.Any(v => v.Id == rows[i].Id)) rows.RemoveAt(i);
        for (int i = 0; i < list.Count; i++)
        {
            var v = list[i];
            int at = -1;
            for (int j = 0; j < rows.Count; j++) if (rows[j].Id == v.Id) { at = j; break; }
            var row = at >= 0 ? rows[at] : new SpeakerRow(engine, v.Id);
            row.Update(v, playing);
            if (at < 0) rows.Insert(Math.Min(i, rows.Count), row);
            else if (at != i) rows.Move(at, Math.Min(i, rows.Count - 1));
        }
        return list;
    }

    /// <summary>What the Play button says.</summary>
    public static string PlayText(IReadOnlyList<SpeakerView> list, bool playing)
    {
        int on = list.Count(v => v.On && v.Found);
        return playing ? "Stop" : on switch { 0 => "Play on speakers", 1 => "Play on 1 speaker", _ => $"Play on {on} speakers" };
    }

    /// <summary>The recording time, or what the speakers are up to; null when there's nothing to say.</summary>
    public static string? StatusText(SpeakerEngine engine) =>
        engine.Recording is { } rec ? $"Recording… {rec.Length:m\\:ss}" : engine.Status;

    public static string NoneFound(SpeakerEngine engine) => engine.Scanning ? "Looking for speakers…"
        : "No speakers found on this network. AirPlay, Chromecast, Sonos, HEOS and DLNA speakers show up here.";

    public event PropertyChangedEventHandler? PropertyChanged;
    void Changed([CallerMemberName] string? p = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    bool Set<T>(ref T field, T value, [CallerMemberName] string? p = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Changed(p);
        return true;
    }
}

/// <summary>The pop-up's Speakers tab: the speakers found, a switch and a volume for each, Play / Stop.</summary>
public partial class SpeakersPanel : UserControl
{
    SpeakerEngine speakers = null!;
    Settings s = null!;
    readonly ObservableCollection<SpeakerRow> speakerRows = new();

    public SpeakersPanel()
    {
        InitializeComponent();
        SpeakerList.ItemsSource = speakerRows;
    }

    public void Attach(SpeakerEngine engine, Settings settings)
    {
        speakers = engine;
        s = settings;
    }

    public void Refresh()
    {
        var list = SpeakerRow.Sync(speakerRows, speakers);
        bool playing = speakers.Playing;
        NoSpeakers.Text = list.Count > 0 ? "" : SpeakerRow.NoneFound(speakers);
        NoSpeakers.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        PlayGlyph.Text = playing ? "" : "";
        PlayText.Text = SpeakerRow.PlayText(list, playing);
        PlayBtn.IsEnabled = playing || list.Any(v => v.On) || s.Speakers.ListenInBrowser;
        var rec = speakers.Recording;
        RecordBtn.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        RecordGlyph.Text = rec != null ? "" : "";
        RecordGlyph.Foreground = rec != null ? new SolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38)) : (Brush)FindResource("TextFillColorPrimaryBrush");
        RecordBtn.ToolTip = rec != null ? "Stop recording" : "Record what plays to a WAV file in Music\\SoundBeam";
        string? status = SpeakerRow.StatusText(speakers);
        SpeakerStatus.Text = status ?? "";
        SpeakerStatus.Visibility = string.IsNullOrEmpty(status) ? Visibility.Collapsed : Visibility.Visible;
    }

    void Scan_Click(object sender, RoutedEventArgs e) => _ = speakers.Scan();
    void Record_Click(object sender, RoutedEventArgs e) => speakers.ToggleRecording();

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (speakers.Playing) speakers.Stop();
        else _ = speakers.Start();
    }
}
