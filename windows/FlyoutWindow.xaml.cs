using System.Windows;
using SoundBeam.Speakers;
using System.Windows.Interop;

namespace SoundBeam;

public sealed record PathChip(string Glyph, string Text, System.Windows.Media.Brush Brush, string Tip);

public sealed record DeviceRow(string Glyph, string Name, string Detail, Visibility PillVisibility, IReadOnlyList<PathChip>? Paths = null)
{
    public Visibility PathsVisibility => Paths is { Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Which headphones or speaker the device has, for the badge in the window ("Has OnePlus Buds Pro 3").</summary>
    public string PillText { get; init; } = "";

    static readonly System.Windows.Media.Brush Ok = Frozen(0x6C, 0xCB, 0x5F), Off = Frozen(0x8A, 0x8A, 0x8A);
    static System.Windows.Media.Brush Frozen(byte r, byte g, byte b)
    {
        var br = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b)); br.Freeze(); return br;
    }

    public const string PhoneGlyph = "", PcGlyph = "";

    /// <summary>
    /// A check or a cross for each way this PC can reach the device right now. A way that is switched off (here or
    /// on that device) says "off" with a dash instead, so it doesn't look like something is broken.
    /// </summary>
    public static IReadOnlyList<PathChip> ChipsFor(Peer p, Settings s) => p.Paths.Select(x =>
    {
        bool offHere = !(x.name switch { "Bluetooth" => s.UseBluetooth, "Wi-Fi" => s.UseWifi, _ => s.UseInternet });
        bool offThere = x.name switch { "Bluetooth" => p.BluetoothOff, "Wi-Fi" => p.WifiOff, _ => p.InternetOff };
        if (offHere || offThere)
            return new PathChip("", x.name + " off", Off,
                offHere ? $"{x.name} is switched off in SoundBeam on this PC" : $"{x.name} is switched off in SoundBeam on {p.Name}");
        return new PathChip(x.ok ? "" : "", x.name, x.ok ? Ok : Off,
            x.ok ? $"Reaching it over {x.name}" : $"Not reaching it over {x.name} right now");
    }).ToList();

    public static DeviceRow For(Peer p, Headset? h)
    {
        var detail = !p.Online ? "Can't reach it right now" : p.Call ? "On a call" : p.Playing ? "Playing" : "Ready";
        if (p.Online && h != null && p.Headsets.Count > 0 && !p.Headsets.ContainsKey(h.Mac)) detail = $"{h.Name} not paired with it";
        return new(p.Plat == "android" ? PhoneGlyph : PcGlyph, p.Name, detail,
            h != null && p.Has(h.Mac) ? Visibility.Visible : Visibility.Collapsed, null) { PillText = h != null ? "Has " + h.Name : "" };
    }
}

/// <summary>
/// The panel that opens from the taskbar icon, styled like Windows 11's quick settings flyouts, with a tab for the
/// headphones and one for the speakers.
/// </summary>
public partial class FlyoutWindow : Window
{
    readonly Settings s;
    readonly IHandoff hub;
    readonly Action<MainWindow.Page> openWindow;
    readonly SpeakerEngine speakers;
    DateTime hiddenAt;

    public FlyoutWindow(Settings settings, IHandoff hub, SpeakerEngine speakers, Action<MainWindow.Page> openWindow)
    {
        s = settings; this.hub = hub; this.speakers = speakers; this.openWindow = openWindow;
        InitializeComponent();
        HeadsetPart.Attach(hub, s);
        SpeakersPart.Attach(speakers, s);
        ShowTab(s.PopupTab == "speakers");
        SourceInitialized += (_, _) => Win11.Style(new WindowInteropHelper(this).Handle, backdrop: Win11.Acrylic);
        Deactivated += (_, _) => { Hide(); hiddenAt = DateTime.UtcNow; };
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) Hide(); };
        // The tabs differ in height: keep the bottom edge just above the taskbar (while it's open in front).
        SizeChanged += (_, _) => { if (IsActive) Place(); };
    }

    bool OnSpeakers => SpeakersTab.IsChecked == true;

    internal void ShowTab(bool speakersTab) => (speakersTab ? SpeakersTab : HeadphonesTab).IsChecked = true;

    /// <summary>Show above the notification area, or hide if it's open (a second click on the icon closes it).</summary>
    public void Toggle()
    {
        if (IsVisible || DateTime.UtcNow - hiddenAt < TimeSpan.FromMilliseconds(300)) { Hide(); return; }
        speakers.ScanIfOld();
        Refresh();
        Show();
        UpdateLayout();
        Place();
        Activate();
    }

    void Place()
    {
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - ActualWidth - 12;
        Top = wa.Bottom - ActualHeight - 12;
    }

    public void Refresh()
    {
        HeadsetPart.Refresh();
        var h = hub.Selected;
        bool here = h?.Connected == true;
        var rows = new List<DeviceRow>
        {
            new(DeviceRow.PcGlyph, s.Name + " (this PC)", here ? "Playing here" : hub.PlayingHere ? "Playing" : "Ready", here ? Visibility.Visible : Visibility.Collapsed)
        };
        foreach (var p in hub.AllPeers) rows.Add(DeviceRow.For(p, h) with { Paths = DeviceRow.ChipsFor(p, s) });
        DeviceList.ItemsSource = rows;
        bool none = hub.AllPeers.Count == 0;
        NoDevices.Text = none ? $"Install SoundBeam on your phone or another PC and type this PC's code {s.Code} there, or join their code under Headphones in the SoundBeam window." : "";
        NoDevices.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        AutoToggle.IsChecked = s.Auto;
        SpeakersPart.Refresh();
    }

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (Footer == null) return; // still loading
        bool sp = OnSpeakers;
        HeadphonesPart.Visibility = sp ? Visibility.Collapsed : Visibility.Visible;
        SpeakersPart.Visibility = sp ? Visibility.Visible : Visibility.Collapsed;
        Footer.Visibility = sp ? Visibility.Collapsed : Visibility.Visible;
        var tab = sp ? "speakers" : "headphones";
        if (s.PopupTab != tab) { s.PopupTab = tab; s.Save(); }
    }

    /// <summary>Opens the window on the page that goes with this tab.</summary>
    void Open_Click(object sender, RoutedEventArgs e) { Hide(); openWindow(OnSpeakers ? MainWindow.Page.Speakers : MainWindow.Page.Headphones); }
    void Auto_Click(object sender, RoutedEventArgs e) { s.Auto = AutoToggle.IsChecked == true; s.Save(); hub.Touch(); }
}
