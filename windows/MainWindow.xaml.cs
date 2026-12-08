using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using SoundBeam.Speakers;

namespace SoundBeam;

/// <summary>
/// SoundBeam's window: a page for each thing it does, picked on the left like in Windows 11 Settings. The phone app
/// has the same pages as tabs.
/// </summary>
public partial class MainWindow : Window
{
    public enum Page { Speakers, Headphones, Sound, Settings }

    static readonly string[] Captions =
    [
        "Play this PC's sound on AirPlay, Chromecast, Sonos and other speakers on your network.",
        "Your Bluetooth headphones or speaker follow you between this PC, your phone and your other PCs.",
        "The equalizer and buffer for everything SoundBeam plays on speakers.",
        "How SoundBeam runs on this PC.",
    ];

    readonly Settings s;
    readonly SpeakerEngine speakers;

    public MainWindow(Settings settings, IHandoff hub, SpeakerEngine speakers, Action quit, Page? page = null)
    {
        s = settings; this.speakers = speakers;
        InitializeComponent();
        SpeakersView.Attach(speakers, s);
        HeadphonesView.Attach(hub, s);
        SoundView.Attach(speakers, s);
        SettingsView.Attach(s, hub, quit);
        SourceInitialized += (_, _) => Win11.Style(new WindowInteropHelper(this).Handle, backdrop: Win11.Mica);
        ShowPage(page ?? (Enum.TryParse(s.Page, true, out Page last) ? last : Page.Speakers));
    }

    public Page Current => (Page)Math.Max(0, Nav.SelectedIndex);

    public void ShowPage(Page p) => Nav.SelectedIndex = (int)p;

    void Nav_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Nav.SelectedIndex < 0) return;
        var p = Current;
        PageTitle.Text = p.ToString();
        PageCaption.Text = Captions[(int)p];
        SpeakersView.Visibility = Vis(p == Page.Speakers);
        HeadphonesView.Visibility = Vis(p == Page.Headphones);
        SoundView.Visibility = Vis(p == Page.Sound);
        SettingsView.Visibility = Vis(p == Page.Settings);
        Scroll.ScrollToTop();
        if (p == Page.Speakers) speakers.ScanIfOld();
        if (p == Page.Settings) SettingsView.CheckFirewall();
        Refresh();
        string name = p.ToString().ToLowerInvariant();
        if (s.Page != name) { s.Page = name; s.Save(); }
    }

    static Visibility Vis(bool on) => on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Redraws the page that's showing; the others catch up when they're picked.</summary>
    public void Refresh()
    {
        switch (Current)
        {
            case Page.Speakers: SpeakersView.Refresh(); break;
            case Page.Headphones: HeadphonesView.Refresh(); break;
            case Page.Sound: SoundView.Refresh(); break;
            case Page.Settings: SettingsView.Refresh(); break;
        }
    }
}
