using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoundBeam.Speakers;
using SoundBeam.Speakers.Discovery;

namespace SoundBeam;

/// <summary>
/// Renders SoundBeam's window and pop-up with made-up speakers and devices to PNG files, in the light and the dark
/// theme, for checking how they look. Nothing is played, scanned, switched or saved, and the windows stay off-screen.
/// </summary>
static class Demo
{
    const string Buds = "A1B2C3D4E5F6", Move = "A1B2C3D4E5F7";

    public static int Run(string dir)
    {
        Directory.CreateDirectory(dir);
        // The pages save as you click around: they get a settings file of their own, so yours stays as it is.
        string temp = Path.Combine(Path.GetTempPath(), "soundbeam-demo-" + Guid.NewGuid().ToString("N")[..8]);
        Settings.FileOverride = Path.Combine(temp, "settings.json");
        var app = new App();
        app.InitializeComponent();
        var s = new Settings { Name = "Studio PC", Code = "K7Q2-M9XP", HeadsetMac = Buds };
        s.Speakers.Selected["net:192.168.1.20"] = "Living Room";
        s.Speakers.Selected["net:192.168.1.21"] = "Kitchen";
        s.Speakers.Selected["net:192.168.1.30"] = "Garden";
        s.Speakers.Volumes["net:192.168.1.20"] = 60;
        s.Speakers.Volumes["net:192.168.1.21"] = 35;
        s.Speakers.DelaysMs["net:192.168.1.21"] = 250;
        s.Speakers.Eq = [6, 5, 4, 2, 0, 0, 0, 0, 0, 0];
        var engine = new SpeakerEngine(s);
        static Dictionary<string, string> Txt() => new();
        engine.Demo(
        [
            new("airplay:LR", "Living Room", NetProtocol.AirPlay2, "192.168.1.20", 7000, Txt(), Model: "Sonos Move 2"),
            new("upnp:LR", "192.168.1.20 - Living Room - RINCON_1", NetProtocol.Sonos, "192.168.1.20", 1400, Txt()),
            new("cast:K", "Kitchen", NetProtocol.Cast, "192.168.1.21", 8009, Txt(), Model: "Google Nest Mini"),
            new("airplay:TV", "Bedroom TV", NetProtocol.AirPlay, "192.168.1.22", 7000, Txt(), Model: "LG TV"),
            new("upnp:TV", "Bedroom TV", NetProtocol.Dlna, "192.168.1.22", 1200, Txt(), Model: "LG TV"),
            new("live:192.168.1.23", "Sam's phone", NetProtocol.Live, "192.168.1.23", 12890, Txt(), Model: "Listening"),
        ],
        [
            ("net:192.168.1.20", SpeakerState.Playing, null),
            ("net:192.168.1.21", SpeakerState.Reconnecting, "the speaker stopped answering"),
        ], playing: true);
        var hub = new DemoHandoff(s);

        int result = 0;
        app.Startup += (_, _) =>
        {
            try
            {
                foreach (bool dark in new[] { false, true })
                {
#pragma warning disable WPF0001 // ThemeMode may still be marked experimental
                    app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
                    string theme = dark ? "dark" : "light";

                    var w = new MainWindow(s, hub, engine, () => { }, MainWindow.Page.Speakers)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                        ShowActivated = false, ShowInTaskbar = false,
                    };
                    w.Root.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
                    w.Show();
                    foreach (var p in Enum.GetValues<MainWindow.Page>())
                    {
                        w.ShowPage(p);
                        // The firewall check runs in the background: show its answer, not "Checking…".
                        if (p == MainWindow.Page.Settings)
                            WaitFor(() => w.SettingsView.FirewallBtn.IsVisible || w.SettingsView.FirewallOk.IsVisible);
                        string name = $"window-{p.ToString().ToLowerInvariant()}-{theme}";
                        Save(w.Root, Path.Combine(dir, name + ".png"));
                        // A long page: the rest of it, as after scrolling down.
                        if (w.Scroll.ScrollableHeight > 0)
                        {
                            w.Scroll.ScrollToEnd();
                            Save(w.Root, Path.Combine(dir, name + "-end.png"));
                        }
                    }
                    // A speaker's connection and delay, as after a click on its arrow.
                    w.ShowPage(MainWindow.Page.Speakers);
                    w.SpeakersView.OpenOptions(0);
                    Save(w.Root, Path.Combine(dir, $"window-speakers-options-{theme}.png"));
                    w.Close();

                    var f = new FlyoutWindow(s, hub, engine, _ => { })
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000, ShowActivated = false,
                    };
                    f.Root.SetResourceReference(Panel.BackgroundProperty, "SolidBackgroundFillColorBaseBrush");
                    f.Show();
                    foreach (bool speakersTab in new[] { false, true })
                    {
                        f.ShowTab(speakersTab);
                        f.Refresh();
                        Save(f.Root, Path.Combine(dir, $"popup-{(speakersTab ? "speakers" : "headphones")}-{theme}.png"));
                    }
                    f.Close();
                }
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(dir, "demo-error.txt"), e.ToString());
                result = 1;
            }
            finally { try { Directory.Delete(temp, true); } catch { } }
            app.Shutdown();
        };
        app.Run();
        return result;
    }

    /// <summary>Keeps the window responsive until <paramref name="done"/> (at most a few seconds).</summary>
    static void WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(8);
        while (!done() && DateTime.UtcNow < until)
        {
            Thread.Sleep(50);
            System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    /// <summary>Lets layout settle, then saves <paramref name="e"/> at 2x.</summary>
    static void Save(FrameworkElement e, string path)
    {
        e.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        e.UpdateLayout();
        var rtb = new RenderTargetBitmap((int)Math.Ceiling(e.ActualWidth * 2), (int)Math.Ceiling(e.ActualHeight * 2), 192, 192, PixelFormats.Pbgra32);
        rtb.Render(e);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var file = File.Create(path);
        enc.Save(file);
    }

    /// <summary>Made-up headphones and devices for the screenshots: nothing here touches Bluetooth or the network.</summary>
    sealed class DemoHandoff(Settings s) : IHandoff
    {
        static readonly DateTime Recently = DateTime.UtcNow.AddHours(1); // stays "reachable" however long the shots take

        public IReadOnlyList<Headset> LocalHeadsets { get; } =
        [
            new(Buds, "OnePlus Buds Pro 3", true, []),
            new(Move, "Move 2", false, []),
        ];
        public Headset? Selected => LocalHeadsets.FirstOrDefault(h => h.Mac == s.HeadsetMac) ?? LocalHeadsets[0];
        public IReadOnlyList<Peer> AllPeers { get; } =
        [
            new Peer
            {
                Id = "phone", Name = "Galaxy S26 Ultra", Plat = "android", LastBluetooth = Recently, LastWifi = Recently,
                Headsets = { [Buds] = ("OnePlus Buds Pro 3", false), [Move] = ("Move 2", false) },
            },
            new Peer { Id = "office", Name = "Office PC", Plat = "windows", Headsets = { [Buds] = ("OnePlus Buds Pro 3", false) } },
        ];
        public Peer? OwnerOf(string mac) => AllPeers.FirstOrDefault(p => p.Online && p.Has(mac));
        public bool Busy => false;
        public string Status => "";
        public bool PlayingHere => true;
        public string BluetoothState => "On";
        public string BluetoothCapabilities => "";
        public string InternetState => "Online";
        public DateTime RelayBlockedUntil => DateTime.MinValue;
        public void Touch() { }
        public void PathsChanged() { }
        public void CodeChanged() { }
        public Task Request(bool force, bool auto = false, bool call = false) => Task.CompletedTask;
        public Task Release() => Task.CompletedTask;
    }
}
