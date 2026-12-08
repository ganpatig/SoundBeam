using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SoundBeam;

/// <summary>The shared headphones or speaker: where it is, and the button to bring it here or let it go.</summary>
public partial class HeadsetCard : UserControl
{
    static readonly Brush Green = Frozen(Color.FromRgb(0x6C, 0xCB, 0x5F));
    static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }

    IHandoff hub = null!;
    Settings s = null!;
    bool wide, updating;

    public HeadsetCard() => InitializeComponent();

    /// <summary>
    /// Wide: the window's Headphones page, with the button on the right (the page picks the device in a row of its
    /// own). Otherwise the taskbar pop-up: the button underneath, and a picker when this PC has several.
    /// </summary>
    public void Attach(IHandoff handoff, Settings settings, bool wide = false)
    {
        hub = handoff; s = settings; this.wide = wide;
        if (!wide) return;
        Grid.SetRow(Actions, 0); Grid.SetColumn(Actions, 2); Grid.SetColumnSpan(Actions, 1);
        Actions.VerticalAlignment = VerticalAlignment.Center;
        Actions.Margin = new Thickness(16, 0, 0, 0);
        foreach (var b in new FrameworkElement[] { MoveBtn, DisconnectBtn }) { b.Margin = new Thickness(0); b.MinWidth = 180; }
    }

    public void Refresh()
    {
        updating = true;
        try
        {
            var h = hub.Selected;
            var list = hub.LocalHeadsets;
            bool here = h?.Connected == true;
            HeadsetName.Text = h?.Name ?? "No headphones or speaker";
            StatusText.Text = Describe(h);
            HeroCircle.Background = (Brush)FindResource(here ? "AccentFillColorDefaultBrush" : "ControlFillColorSecondaryBrush");
            HeroGlyph.Foreground = (Brush)FindResource(here ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
            StatusDot.Fill = here ? Green : (Brush)FindResource("TextFillColorTertiaryBrush");
            MoveBtn.Visibility = here ? Visibility.Collapsed : Visibility.Visible;
            MoveBtn.IsEnabled = h != null && !hub.Busy;
            MoveText.Text = hub.Busy ? "Switching…" : "Use on this PC";
            DisconnectBtn.Visibility = here ? Visibility.Visible : Visibility.Collapsed;
            HeadsetPick.Visibility = !wide && list.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
            HeadsetPick.ItemsSource = list;
            HeadsetPick.SelectedItem = list.FirstOrDefault(x => x.Mac == h?.Mac);
        }
        finally { updating = false; }
    }

    string Describe(Headset? h)
    {
        if (h == null) return "Pair headphones or a speaker in Bluetooth settings";
        if (hub.Busy) return hub.Status;
        if (h.Connected) return "Connected to this PC";
        var o = hub.OwnerOf(h.Mac);
        return o != null ? $"Connected to {o.Name}" : "Not connected";
    }

    void Move_Click(object sender, RoutedEventArgs e) { _ = hub.Request(force: true); Refresh(); }
    void Disconnect_Click(object sender, RoutedEventArgs e) => _ = hub.Release();

    void HeadsetPick_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updating || HeadsetPick.SelectedItem is not Headset h) return;
        s.HeadsetMac = h.Mac; s.Save(); hub.Touch();
    }
}
