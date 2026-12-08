using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SoundBeam;

/// <summary>The window's Settings page: this PC's name, starting with Windows, network access, and help.</summary>
public partial class SettingsPage : UserControl
{
    const string ProjectUrl = "https://github.com/ganpatig/SoundBeam";

    Settings s = null!;
    IHandoff hub = null!;
    Action quit = null!;

    public SettingsPage() => InitializeComponent();

    public void Attach(Settings settings, IHandoff handoff, Action quit)
    {
        s = settings; hub = handoff; this.quit = quit;
        VersionText.Text = $"SoundBeam {typeof(App).Assembly.GetName().Version?.ToString(3)}";
    }

    public void Refresh()
    {
        if (!NameBox.IsKeyboardFocusWithin) NameBox.Text = s.Name;
        StartupToggle.IsChecked = AutoStart.Enabled;
    }

    /// <summary>Looks the firewall rule up: netsh takes a moment, so it runs when the page opens, not on every redraw.</summary>
    public async void CheckFirewall()
    {
        bool ok = await Task.Run(Firewall.RuleExists);
        FirewallBtn.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        FirewallOk.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        FirewallCaption.Text = ok
            ? "Your other devices and speakers can reach this PC on your local network"
            : "Allow SoundBeam through Windows Firewall so your other devices and speakers can reach it (local network only)";
    }

    void Name_Key(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Name_Commit(sender, e); }
    void Name_Commit(object sender, RoutedEventArgs e)
    {
        var n = string.IsNullOrWhiteSpace(NameBox.Text) ? Environment.MachineName : NameBox.Text.Trim();
        if (n == s.Name) return;
        s.Name = n; s.Save(); hub.Touch();
    }

    void Startup_Click(object sender, RoutedEventArgs e) => AutoStart.Enabled = StartupToggle.IsChecked == true;

    async void Firewall_Click(object sender, RoutedEventArgs e)
    {
        FirewallBtn.IsEnabled = false;
        await Task.Run(Firewall.AddRule);
        FirewallBtn.IsEnabled = true;
        CheckFirewall();
    }

    void Log_Click(object sender, RoutedEventArgs e) => Open(Log.Dir);
    void Project_Click(object sender, RoutedEventArgs e) => Open(ProjectUrl);
    void Quit_Click(object sender, RoutedEventArgs e) => quit();

    static void Open(string target) { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch { } }
}
