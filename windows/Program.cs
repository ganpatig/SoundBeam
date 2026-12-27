namespace SoundBeam;

static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--demo-icons")
        {
            // Writes the tray icon states, 4x enlarged on the taskbar colour, to the given folder.
            var iconApp = new App();
            iconApp.BuildIcons();
            foreach (var (st, ic) in iconApp.icons)
            {
                using var bmp = ic.ToBitmap();
                using var big = new System.Drawing.Bitmap(bmp.Width * 4, bmp.Height * 4);
                using (var g = System.Drawing.Graphics.FromImage(big))
                {
                    g.Clear(System.Drawing.Color.FromArgb(0x20, 0x20, 0x20));
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                    g.DrawImage(bmp, 0, 0, big.Width, big.Height);
                }
                big.Save(Path.Combine(args[1], $"icon-{st}.png"));
            }
            return 0;
        }
        if (args.Length > 1 && args[0] == "--demo-window")
            return Demo.Run(args[1]);
        if (args.Length > 0 && args[0] == "--demo-toast")
        {
            // Shows the switch notices once (for checking how they look).
            var demo = new App();
            demo.InitializeComponent();
            demo.Startup += async (_, _) =>
            {
                var t = new ToastWindow();
                t.Show("OnePlus Buds switched to this PC", "From Pixel 9", true, null);
                await Task.Delay(2500);
                t.Show("Couldn't switch Garden speaker to Pixel 9", "Pixel 9 didn't connect them. Click to take them back.", false, null);
                await Task.Delay(5000);
                demo.Shutdown();
            };
            demo.Run();
            return 0;
        }
        if (args.Length > 0 && args[0].StartsWith("--") && args[0] != "--tray")
            return Cli.Run(args);
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SoundBeam.Show", out bool first);
        if (!first) { show.Set(); return 0; }   // already running: ask it to open its window
        FromBlueHop.Migrate();
        Log.Write("SoundBeam " + (typeof(Program).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "?") + " starting");
        var app = new App();
        app.InitializeComponent();
        app.Startup += (_, _) => app.Start(show, open: args.Length == 0 || args.Contains("--flyout"));
        app.Run();
        return 0;
    }
}

/// <summary>SoundBeam's Windows app used to be BlueHop: it takes over BlueHop's settings and place.</summary>
static class FromBlueHop
{
    public static void Migrate()
    {
        // Two copies would answer for this PC: stop the old one if it's still running.
        foreach (var p in System.Diagnostics.Process.GetProcessesByName("BlueHop"))
            using (p) try { p.Kill(); p.WaitForExit(3000); } catch { }
        AutoStart.Remove("BlueHop");
        var old = Path.Combine(Path.GetDirectoryName(Log.Dir)!, "BlueHop");
        if (File.Exists(Path.Combine(Log.Dir, "settings.json")) || !File.Exists(Path.Combine(old, "settings.json"))) return;
        // The same pair code, id, headphones and devices; services-off.txt lists headphone services switched off for a
        // handoff, which have to come back on.
        Directory.CreateDirectory(Log.Dir);
        foreach (var f in new[] { "settings.json", "services-off.txt" })
            if (File.Exists(Path.Combine(old, f))) File.Copy(Path.Combine(old, f), Path.Combine(Log.Dir, f));
        var s = Settings.Load();
        // Start as on a first run: start with Windows, and the settings open once (the firewall rule was BlueHop's).
        s.FirewallAsked = false;
        s.Save();
        Log.Write("took over BlueHop's settings");
    }
}

static class Cli
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

    public static int Run(string[] a)
    {
        if (a[0].StartsWith("--speakers-")) return Speakers.SpeakerCli.Run(a);
        AttachConsole(-1);
        Log.Console = true;
        var list = BtAudio.List();
        switch (a[0])
        {
            case "--list":
                foreach (var h in list) Console.WriteLine($"{h.Mac}  {(h.Connected ? "connected   " : "disconnected")}  {h.Name}  ({h.FilterIds.Count} filters)");
                Console.WriteLine($"peak={BtAudio.DefaultOutputPeak():0.000}");
                return 0;
            case "--connect" or "--disconnect":
                var hs = list.FirstOrDefault(x => x.Mac.Equals(a[1], StringComparison.OrdinalIgnoreCase) || x.Name.Contains(a[1], StringComparison.OrdinalIgnoreCase));
                if (hs == null) { Console.WriteLine("not found"); return 1; }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var ok = (a[0] == "--connect" ? BtAudio.ConnectAsync(hs.Mac, true) : BtAudio.DisconnectAsync(hs.Mac)).Result;
                Console.WriteLine($"{(ok ? "done" : "failed")} in {sw.Elapsed.TotalSeconds:0.0} s");
                return ok ? 0 : 1;
            case "--ks":
                BtAudio.Raw(list.First(x => x.Mac == a[1].ToUpperInvariant()), uint.Parse(a[2]), uint.Parse(a[3]));
                return 0;
            case "--svc":
                foreach (var (g, e) in BtService.Set(a[1], a[2] == "1", BtService.A2dpSink))
                    Console.WriteLine($"{g} -> {e}");
                return 0;
            case "--ksfilters":
                {
                    var infos = Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(
                        "System.Devices.InterfaceClassGuid:=\"{6994AD04-93EF-11D0-A3CC-00A0C9223196}\"").AsTask().Result;
                    foreach (var di in infos)
                        if (di.Id.Contains("intcbt", StringComparison.OrdinalIgnoreCase) || di.Id.Contains("bthenum", StringComparison.OrdinalIgnoreCase))
                            Console.WriteLine($"{di.IsEnabled} {di.Name} | {di.Id}");
                    return 0;
                }
            case "--firewall":
                bool inside = Firewall.LetsIn();
                Console.WriteLine(inside ? "Windows Firewall lets your devices reach this SoundBeam" : "Windows Firewall keeps your devices away from this SoundBeam");
                return inside ? 0 : 1;
            case "--endpoints":
                foreach (var l in BtAudio.DescribeEndpoints()) Console.WriteLine(l);
                return 0;
        }
        return 2;
    }
}
