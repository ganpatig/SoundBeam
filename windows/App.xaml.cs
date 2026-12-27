using System.Windows;
using SoundBeam.Speakers;
using Forms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace SoundBeam;

public partial class App : Application
{
    Settings s = null!;
    Hub hub = null!;
    SpeakerEngine speakers = null!;
    SoundWatch sound = null!;
    CallWatch calls = null!;
    SleepWatch? sleep;
    Home home = null!;
    Forms.NotifyIcon icon = null!;
    PickerWindow picker = null!;
    VolumePicture? volume;
    SettingsWindow? settings;
    ToastWindow? toast;
    bool lastDark;
    (TrayState, string) shown;
    int errors;

    public void Start(EventWaitHandle showSignal, bool open)
    {
        s = Settings.Load();
        // Should something go wrong all the same: it's in the log, and this PC doesn't stay silent
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Log.Write("stopped by an error: " + e.ExceptionObject);
            Speakers.Audio.PcVolume.RestoreKept(s, Log.Write);
        };
        sound = new SoundWatch();
        calls = new CallWatch();
        speakers = new SpeakerEngine(s);
        hub = new Hub(s, new Net(s), new WindowsHeadphones());
        hub.Attach(speakers);
        home = new Home(s, hub, speakers);
        // Windows tells when something changes; each part hears what concerns it
        sound.Started += hub.PlaybackStarted;
        sound.Changed += () => hub.SetPlaying(sound.Playing && !speakers.SoundOnSpeakers);
        sound.OutputsChanged += () => { hub.HeadphonesChanged(); home.OutputsChanged(); };
        calls.Changed += () => hub.SetCall(calls.InCall);
        // A speaker that shows a code to pair with (Apple TV, some AirPlay TVs): ask for it while the caller waits.
        speakers.PinPrompt = name => Dispatcher.Invoke(() => PinWindow.Ask(name));
        speakers.KeyPressed += p => Dispatcher.BeginInvoke(() => (volume ??= new VolumePicture()).Show(p));
        // Short notices pop up above the taskbar and go away on their own (nothing piles up in the notification center).
        hub.Notify += n => Dispatcher.BeginInvoke(() => (toast ??= new ToastWindow()).Show(n.Title, n.Text, n.Ok, n.Click));

        picker = new PickerWindow(s, home);
        picker.SettingsWanted += OpenSettings;
        BuildIcons();
        icon = new Forms.NotifyIcon { Icon = icons[TrayState.Pc], Visible = true, Text = "SoundBeam" };
        icon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) picker.Toggle();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
        home.Changed += b => Dispatcher.BeginInvoke(() => ShowIcon(b));
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, _) => Dispatcher.BeginInvoke(() => { if (Theme.TaskbarDark != lastDark) { BuildIcons(); shown = default; ShowIcon(home.Board); } });

        // A second launch (Start menu, desktop shortcut) opens the list of the running copy.
        new Thread(() => { while (showSignal.WaitOne()) Dispatcher.BeginInvoke(picker.Open); }) { IsBackground = true }.Start();

        if (!s.FirewallAsked)
        {
            s.FirewallAsked = true; s.Save();
            if (!AutoStart.Enabled) AutoStart.Enabled = true;
            OpenSettings(); // setting up: the pair code and your devices
        }
        else if (open) Dispatcher.BeginInvoke(picker.Open, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        // A newer copy started from another folder: start that one with Windows from now on.
        if (AutoStart.Enabled) AutoStart.Enabled = true;

        sleep = new SleepWatch(speakers.PcSleeps);
        SessionEnding += (_, _) => { speakers.PcSleeps(); Quit(); };
        // One picture that can't be drawn doesn't end the music
        DispatcherUnhandledException += (_, e) => { Log.Write("error: " + e.Exception); e.Handled = ++errors < 20; };
    }

    void OpenSettings()
    {
        if (settings == null)
        {
            settings = new SettingsWindow(s, hub, speakers, Quit);
            settings.Closed += (_, _) => settings = null;
            settings.Show();
        }
        if (settings.WindowState == WindowState.Minimized) settings.WindowState = WindowState.Normal;
        settings.Activate();
    }

    void ShowMenu()
    {
        var m = new System.Windows.Controls.ContextMenu();
        foreach (var (text, click) in new (string, Action)[] { ("Open SoundBeam", picker.Open), ("Settings", OpenSettings), ("Quit SoundBeam", Quit) })
        {
            var i = new System.Windows.Controls.MenuItem { Header = text };
            i.Click += (_, _) => click();
            m.Items.Add(i);
        }
        m.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        m.IsOpen = true;
        // Context menus need a foreground window to close when clicking elsewhere.
        if (System.Windows.Interop.HwndSource.FromVisual(m) is System.Windows.Interop.HwndSource src) SetForegroundWindow(src.Handle);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);

    void Quit()
    {
        icon.Visible = false;
        icon.Dispose();
        sleep?.Dispose();
        home.Dispose();
        speakers.Dispose(); // stops the speakers and gives this PC its own volume back
        hub.Dispose();
        sound.Dispose();
        calls.Dispose();
        Shutdown();
    }

    /// <summary>What the tray icon shows, readable without opening anything: where this PC's sound plays.</summary>
    internal enum TrayState { Pc, Headphones, Away, Moving }
    internal readonly Dictionary<TrayState, Drawing.Icon> icons = new();

    void ShowIcon(Board b)
    {
        var on = b.Places.Where(p => p.On).ToList();
        string where = on.Count == 0 ? "no sound output" : string.Join(", ", on.Select(p => p.Name));
        var state = on.Any(p => p.Busy) ? TrayState.Moving : on.Any(p => p.CanJoin) ? TrayState.Away : on.Any(p => p.Kind == PlaceKind.Headphones) ? TrayState.Headphones : TrayState.Pc;
        if (shown == (state, where)) return;
        shown = (state, where);
        icon.Icon = icons[state];
        string t = "SoundBeam: " + where;
        icon.Text = t.Length > 127 ? t[..127] : t;
    }

    internal void BuildIcons()
    {
        lastDark = Theme.TaskbarDark;
        foreach (var i in icons.Values) i.Dispose();
        icons.Clear();
        var fg = lastDark ? Drawing.Color.White : Drawing.Color.Black;
        const string Headphones = "\uE7F6", Speakers = "\uE7F5";
        // On speakers in the house: a blue dot. Moving: an amber one.
        icons[TrayState.Pc] = Glyph(Speakers, fg, null);
        icons[TrayState.Headphones] = Glyph(Headphones, fg, null);
        icons[TrayState.Away] = Glyph(Speakers, fg, Drawing.Color.FromArgb(0x2F, 0x9B, 0xFF));
        icons[TrayState.Moving] = Glyph(Speakers, fg, Drawing.Color.FromArgb(0xFF, 0xB9, 0x00));
    }

    static Drawing.Icon Glyph(string glyph, Drawing.Color fg, Drawing.Color? dot)
    {
        int size = (int)Math.Round(16 * Forms.Screen.PrimaryScreen!.Bounds.Width / (double)SystemParameters.PrimaryScreenWidth);
        size = Math.Clamp(size, 16, 64);
        using var bmp = new Drawing.Bitmap(size, size);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            var sf = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
            using (var font = new Drawing.Font("Segoe Fluent Icons", size * 0.82f, Drawing.GraphicsUnit.Pixel))
            using (var brush = new Drawing.SolidBrush(fg))
                g.DrawString(glyph, font, brush, new Drawing.RectangleF(0, 0, size, size), sf);
            if (dot is { } c)
            {
                float d = size * 0.42f;
                using var b = new Drawing.SolidBrush(c);
                g.FillEllipse(b, size - d, size - d, d, d);
            }
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
