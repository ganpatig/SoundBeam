using System.Net;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SoundBeam.Speakers;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam;

/// <summary>
/// Draws SoundBeam's windows with made-up speakers and devices to PNG files, in the light and the dark theme, for
/// checking how they look. Nothing is played, searched, switched or saved, and no window is ever on screen.
/// </summary>
static class Demo
{
    const string Buds = "A1B2C3D4E5F6", Move = "A1B2C3D4E5A7";

    sealed class NoLink : ILink
    {
        public string SelfId => "demo";
        public event Action<JsonObject, Via>? Received;
        public event Action? NetworkChanged { add { } remove { } }
        public event Action<string>? HeadsetHeard { add { } remove { } }
        public Func<IEnumerable<string>> Macs { set { } }
        public void Say(JsonObject m) => Received?.Invoke(m, Via.Wifi);
        public void Tell(JsonObject m, bool nearby = false) { }
        public void Send(JsonObject m, string id, bool nearby = false) { }
        public void Listen(bool nearby) { }
        public void WatchFor(IReadOnlyList<string> headsets) { }
        public void CodeChanged() { }
        public TimeSpan? ClockOff => null;
        public void Dispose() { }
    }

    sealed class NoHeadphones : IHeadphones
    {
        public List<Headset> List() => [new(Buds, "OnePlus Buds", false, []) { Worn = true }, new(Move, "Garden speaker", false, [])];
        public Task<bool> Connect(string mac, bool deep) => Task.FromResult(false);
        public Task<bool> Disconnect(string mac) => Task.FromResult(true);
        public Task PauseMusic() => Task.CompletedTask;
    }

    public static int Run(string dir)
    {
        Directory.CreateDirectory(dir);
        // Settings of their own, so yours stay as they are
        string temp = Path.Combine(Path.GetTempPath(), "soundbeam-demo-" + Guid.NewGuid().ToString("N")[..8]);
        Settings.FileOverride = Path.Combine(temp, "settings.json");
        var app = new App();
        app.InitializeComponent();
        var s = new Settings { Name = "Studio PC", Code = "K7Q2-M9XP-4HDT" };
        s.Speakers.Volumes["net:192.168.1.20"] = 62;
        s.Speakers.Volumes["net:192.168.1.21"] = 35;
        s.Speakers.Eq = [6, 5, 4, 2, 0, 0, 0, 0, 0, 0];
        var engine = new SpeakerEngine(s, new EngineParts { Search = _ => [], Answers = (_, _) => true });
        static Dictionary<string, string> Txt() => new();
        engine.Demo(
        [
            new("airplay:LR", "Living Room", NetProtocol.AirPlay2, "192.168.1.20", 7000, Txt(), Model: "Sonos Move 2"),
            new("upnp:LR", "192.168.1.20 - Living Room - RINCON_1", NetProtocol.Sonos, "192.168.1.20", 1400, Txt()),
            new("cast:K", "Kitchen", NetProtocol.Cast, "192.168.1.21", 8009, Txt(), Model: "Google Nest Mini"),
            new("airplay:TV", "Bedroom TV", NetProtocol.AirPlay, "192.168.1.22", 7000, Txt(), Model: "LG TV"),
        ], [("net:192.168.1.20", SpeakerState.Playing, null)]);
        var link = new NoLink();
        var hub = new Hub(s, link, new NoHeadphones());
        hub.Attach(engine);
        Thread.Sleep(300);
        link.Say(JsonNode.Parse("""{"type":"hello","from":"phone1","name":"Pixel 9","plat":"android","playing":true,"hs":[{"h":"A1B2C3D4E5F6","n":"OnePlus Buds","c":true}],"sp":[{"i":["cast:K"],"n":"Kitchen","v":35}]}""")!.AsObject());

        int result = 0;
        app.Startup += (_, _) =>
        {
            try
            {
                var outputs = new List<Output> { new("a", "Speakers", OutputKind.Speakers, true) };
                Board Now(string? going = null) => Home.Draw(outputs, hub.Headsets, hub.Moving, hub.OwnerOf, engine.List(), going, new Dictionary<string, int> { ["a"] = 45 }, engine.Notice, false);
                foreach (bool dark in new[] { false, true })
                {
#pragma warning disable WPF0001 // ThemeMode may still be marked experimental
                    app.ThemeMode = dark ? ThemeMode.Dark : ThemeMode.Light;
#pragma warning restore WPF0001
                    string t = dark ? "dark" : "light";
                    using var home = new Home(s, hub, engine);
                    void Picker(string name, Board b)
                    {
                        var picker = new PickerWindow(s, home);
                        picker.ShowSong(new NowPlaying("Clair de lune", "Claude Debussy", "Suite bergamasque", 300, 60, 0, true, Cover()));
                        picker.Show(b);
                        Draw(picker, 372, Path.Combine(dir, $"{name}-{t}.png"), dark);
                    }
                    Picker("picker", Now());
                    Picker("picker-moving", Now("bt:" + Buds));
                    Picker("picker-friend", Home.Draw(outputs, hub.Headsets, null, hub.OwnerOf, [new("net:p", "Galaxy S26", true, SpeakerState.Playing, null, 100, true, false, true)], null, new Dictionary<string, int> { ["a"] = 45 }, null, false));
                    var picture = new VolumePicture();
                    picture.Draw(new KeyPicture("Living Room", 62, false, false));
                    Draw(picture, 292, Path.Combine(dir, $"volume-{t}.png"), dark);
                    var settings = new SettingsWindow(s, hub, engine, () => { });
                    settings.OpenFirst();
                    Draw(settings, 720, Path.Combine(dir, $"settings-{t}.png"), dark);
                    settings.Close();
                }
                Speed(s, hub, engine, Now, Path.Combine(dir, "speed.txt"));
            }
            catch (Exception e)
            {
                File.WriteAllText(Path.Combine(dir, "error.txt"), e.ToString());
                result = 1;
            }
            app.Shutdown();
        };
        app.Run();
        try { Directory.Delete(temp, true); } catch (IOException) { }
        return result;
    }

    /// <summary>How long the list takes to draw a change: while a volume key is held it changes 30 times a second.</summary>
    static void Speed(Settings s, Hub hub, SpeakerEngine engine, Func<string?, Board> now, string file)
    {
        using var home = new Home(s, hub, engine);
        var picker = new PickerWindow(s, home);
        var content = (FrameworkElement)picker.Content;
        picker.Content = null;
        var host = new Border { Child = content, Width = 372 };
        using var src = new System.Windows.Interop.HwndSource(new("speed") { WindowStyle = 0, PositionX = -4000, PositionY = -4000, Width = 372, Height = 900 }) { RootVisual = host };
        var t = System.Diagnostics.Stopwatch.StartNew();
        picker.Show(now(null));
        host.UpdateLayout();
        double first = t.Elapsed.TotalMilliseconds;
        var board = now(null);
        var each = new List<double>();
        for (int i = 0; i < 300; i++)
        {
            var b = board with { Places = board.Places.Select(p => p.On ? p with { Volume = i % 100 } : p).ToList() };
            t.Restart();
            picker.Show(b);
            host.UpdateLayout();
            host.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Render);
            each.Add(t.Elapsed.TotalMilliseconds);
        }
        each.Sort();
        var made = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 300; i++) now(null);
        File.WriteAllText(file, FormattableString.Invariant($"first drawing {first:0.0} ms, a change {each[150]:0.00} ms (slowest of 300: {each[^1]:0.0} ms), putting the list together {made.Elapsed.TotalMilliseconds / 300:0.000} ms\n"));
    }

    static byte[] Cover()
    {
        var v = new DrawingVisual();
        using (var dc = v.RenderOpen()) dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(0x35, 0x5C, 0x9C), Color.FromRgb(0xE8, 0xA8, 0x7C), 60), null, new Rect(0, 0, 200, 200));
        var b = new RenderTargetBitmap(200, 200, 96, 96, PixelFormats.Pbgra32);
        b.Render(v);
        var enc = new JpegBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(b));
        var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    /// <summary>The window's content, laid out as on screen, without a window.</summary>
    static void Draw(Window w, double width, string file, bool dark)
    {
        var content = (FrameworkElement)w.Content;
        w.Content = null;
        if (content is ScrollViewer sv) // the whole page, not just what fits
        {
            content = (FrameworkElement)sv.Content;
            sv.Content = null;
        }
        var host = new Border { Background = new SolidColorBrush(dark ? Color.FromRgb(0x24, 0x24, 0x24) : Color.FromRgb(0xF3, 0xF3, 0xF3)), Child = content, Width = width };
        using var src = new System.Windows.Interop.HwndSource(new("demo") { WindowStyle = 0, PositionX = -4000, PositionY = -4000, Width = (int)width, Height = 100 }) { RootVisual = host, SizeToContent = SizeToContent.Height };
        host.Measure(new Size(width, double.PositiveInfinity));
        host.Arrange(new Rect(host.DesiredSize));
        host.UpdateLayout();
        // Let what slides and fades in finish
        var until = DateTime.UtcNow.AddMilliseconds(260);
        while (DateTime.UtcNow < until)
            host.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        host.UpdateLayout();
        const double scale = 1.5;
        var bmp = new RenderTargetBitmap((int)Math.Ceiling(host.ActualWidth * scale), (int)Math.Ceiling(host.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(host);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using (var f = File.Create(file)) enc.Save(f);
        host.Child = null;
        w.Content = content;
    }
}
