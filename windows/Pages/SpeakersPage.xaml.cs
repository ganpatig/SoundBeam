using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SoundBeam.Speakers;

namespace SoundBeam;

/// <summary>
/// The window's Speakers page: Play, the speakers found with their volume (and, behind an arrow, how each one is
/// reached and its delay), and the options for playing on speakers.
/// </summary>
public partial class SpeakersPage : UserControl
{
    static readonly Brush Red = Frozen(Color.FromRgb(0xD1, 0x34, 0x38));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    SpeakerEngine speakers = null!;
    Settings s = null!;
    readonly ObservableCollection<SpeakerRow> rows = new();

    public SpeakersPage()
    {
        InitializeComponent();
        SpeakerList.ItemsSource = rows;
    }

    public void Attach(SpeakerEngine engine, Settings settings) { speakers = engine; s = settings; }

    public void Refresh()
    {
        var list = SpeakerRow.Sync(rows, speakers);
        bool playing = speakers.Playing;
        // The speakers that play (or would): on, and found on this network. Same count as the Play button.
        var on = list.Where(v => v.On).ToList();
        var picked = on.Where(v => v.Found).Select(v => v.Name).ToList();
        PlayTitle.Text = playing ? "Playing" : "Not playing";
        PlayStatus.Text = SpeakerRow.StatusText(speakers)
            ?? (picked.Count > 0 ? string.Join(", ", picked)
                : on.Count > 0 ? "The speakers you turned on aren't on this network right now"
                : s.Speakers.ListenInBrowser ? "For listeners in a browser or VLC" : "Turn on a speaker below, then select Play");
        PlayCircle.Background = (Brush)FindResource(playing ? "AccentFillColorDefaultBrush" : "ControlFillColorSecondaryBrush");
        PlayCircleGlyph.Foreground = (Brush)FindResource(playing ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
        PlayGlyph.Text = playing ? "" : "";
        PlayText.Text = SpeakerRow.PlayText(list, playing);
        PlayBtn.IsEnabled = playing || list.Any(v => v.On) || s.Speakers.ListenInBrowser;
        var rec = speakers.Recording;
        RecordBtn.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        RecordGlyph.Text = rec != null ? "" : "";
        RecordGlyph.Foreground = rec != null ? Red : (Brush)FindResource("TextFillColorPrimaryBrush");
        RecordBtn.ToolTip = rec != null ? "Stop recording" : "Record what plays to a WAV file in Music\\SoundBeam";
        NoSpeakers.Text = list.Count > 0 ? "" : SpeakerRow.NoneFound(speakers);
        NoSpeakers.Visibility = list.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        MutePcToggle.IsChecked = s.Speakers.MutePc;
        ListenToggle.IsChecked = s.Speakers.ListenInBrowser;
        var urls = speakers.ListenUrls;
        ListenText.Text = urls.Count > 0 ? string.Join("\n", urls)
            : "Any computer on your Wi-Fi can listen to what plays, while SoundBeam plays on speakers";
    }

    void Options_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SpeakerRow r) r.Expanded = !r.Expanded;
    }

    /// <summary>Opens a speaker's connection and delay settings, as a click on its arrow does (for screenshots).</summary>
    internal void OpenOptions(int index) { if (index < rows.Count) rows[index].Expanded = true; }

    void Scan_Click(object sender, RoutedEventArgs e) => _ = speakers.Scan();
    void Record_Click(object sender, RoutedEventArgs e) => speakers.ToggleRecording();
    void MutePc_Click(object sender, RoutedEventArgs e) => speakers.SetMutePc(MutePcToggle.IsChecked == true);
    void Listen_Click(object sender, RoutedEventArgs e) => speakers.SetListen(ListenToggle.IsChecked == true);

    void Play_Click(object sender, RoutedEventArgs e)
    {
        if (speakers.Playing) speakers.Stop();
        else _ = speakers.Start();
    }
}
