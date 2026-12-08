using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SoundBeam;

/// <summary>
/// The window's Headphones page: the shared headphones or speaker, the devices it moves between (and the pair code
/// that groups them), and the ways those devices reach each other.
/// </summary>
public partial class HeadphonesPage : UserControl
{
    Settings s = null!;
    IHandoff hub = null!;
    bool updating;

    public HeadphonesPage() => InitializeComponent();

    public void Attach(IHandoff handoff, Settings settings)
    {
        hub = handoff; s = settings;
        HeadsetPart.Attach(hub, s, wide: true);
    }

    public void Refresh()
    {
        HeadsetPart.Refresh();
        updating = true;
        try
        {
            var list = hub.LocalHeadsets;
            var h = hub.Selected;
            HeadsetBox.ItemsSource = list;
            HeadsetBox.SelectedItem = list.FirstOrDefault(x => x.Mac == h?.Mac);
            HeadsetBox.IsEnabled = list.Count > 0;
            AutoToggle.IsChecked = s.Auto;
            CodeText.Text = s.Code;
            var peers = hub.AllPeers;
            DeviceList.ItemsSource = peers.Select(p => DeviceRow.For(p, h) with { Paths = DeviceRow.ChipsFor(p, s) }).ToList();
            int online = peers.Count(p => p.Online);
            DevicesCaption.Text = peers.Count == 0
                ? "None found yet. Install SoundBeam on your other devices and give them this pair code."
                : $"{online} of {peers.Count} device{(peers.Count == 1 ? "" : "s")} reachable right now";
            Welcome.Visibility = peers.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            WifiToggle.IsChecked = s.UseWifi;
            WifiCaption.Text = "The fastest way, used whenever your devices share a network." +
                (new[] { s.UseWifi, s.UseBluetooth, s.UseInternet }.Count(x => x) == 1 ? " Keep at least one way on." : "");
            BleToggle.IsChecked = s.UseBluetooth;
            NetToggle.IsChecked = s.UseInternet;
            BleCaption.Text = "Talk to nearby devices directly when they're not on the same network. " + hub.BluetoothState switch
            {
                "On" => "Working.",
                "Send only" => "This PC's Bluetooth can send but not receive, so it reaches your phone but your phone can't reach it this way.",
                "Not supported" => "This PC's Bluetooth doesn't support it.",
                "Off" => "",
                var x => x + ".",
            };
            // What this PC's Bluetooth can do, and whether the headphones announce themselves (then no blind tries).
            if (hub.BluetoothState != "Off" && hub.BluetoothCapabilities != "") BleCaption.Text += Environment.NewLine + hub.BluetoothCapabilities;
            if (h is { } sel && s.AnnouncingHeadsets.Contains(sel.Mac))
                BleCaption.Text += Environment.NewLine + $"{sel.Name} announce themselves when they're out of the case, so SoundBeam just listens for them.";
            NetCaption.Text = "Reach your devices on any network through an end-to-end encrypted relay (ntfy). " + hub.InternetState switch
            {
                "Online" => "Connected.",
                "Off" => "",
                "Connecting" => "Connecting…",
                "Limit" => $"The free relay's daily message limit is used up; it's back at {hub.RelayBlockedUntil.ToLocalTime():HH:mm}. Bluetooth and Wi-Fi keep working.",
                _ => "No internet right now.",
            };
        }
        finally { updating = false; }
    }

    void Headset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updating || HeadsetBox.SelectedItem is not Headset h) return;
        s.HeadsetMac = h.Mac; s.Save(); hub.Touch();
    }

    void Auto_Click(object sender, RoutedEventArgs e) { s.Auto = AutoToggle.IsChecked == true; s.Save(); hub.Touch(); }

    // At least one way has to stay on, or the devices can't reach each other at all.
    void SetPath(Action<bool> set, bool on)
    {
        set(on);
        if (!s.UseWifi && !s.UseBluetooth && !s.UseInternet) set(true);
        s.Save(); hub.PathsChanged(); Refresh();
    }
    void Wifi_Click(object sender, RoutedEventArgs e) => SetPath(v => s.UseWifi = v, WifiToggle.IsChecked == true);
    void Ble_Click(object sender, RoutedEventArgs e) => SetPath(v => s.UseBluetooth = v, BleToggle.IsChecked == true);
    void Net_Click(object sender, RoutedEventArgs e) => SetPath(v => s.UseInternet = v, NetToggle.IsChecked == true);

    void Code_Key(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Join_Click(sender, e); }

    void Join_Click(object sender, RoutedEventArgs e)
    {
        var c = CodeBox.Text.Trim().ToUpperInvariant();
        if (Net.NormalizeCode(c).Length < 6) { JoinCaption.Text = "That code is too short. Pair codes look like K7Q2-M9XP."; return; }
        if (Net.NormalizeCode(c) == Net.NormalizeCode(s.Code)) { JoinCaption.Text = "That's already this PC's code."; return; }
        SetCode(c);
        CodeBox.Text = "";
        JoinCaption.Text = $"Joined {c}. Your other devices with this code show up under Devices in this group within a few seconds.";
    }

    void SetCode(string c)
    {
        s.Code = c; s.Save(); hub.CodeChanged();
        CodeText.Text = c;
    }

    void NewCode_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show(Window.GetWindow(this)!, "Your other devices will stop switching with this PC until you enter the new code on them too.",
            "Make a new pair code?", MessageBoxButton.OKCancel, MessageBoxImage.None);
        if (r != MessageBoxResult.OK) return;
        SetCode(Settings.NewCode());
    }

    void Copy_Click(object sender, RoutedEventArgs e) { try { Clipboard.SetText(s.Code); } catch { } }

    void Bluetooth_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
}
