using System.Diagnostics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SoundBeam.Speakers;
using SoundBeam.Speakers.Audio;

namespace SoundBeam;

/// <summary>Everything that isn't choosing a place to play: your devices, headphones, each speaker, sound, and extras.</summary>
sealed class SettingsWindow : Window
{
    const string ProjectUrl = "https://github.com/ganpatig/SoundBeam";

    readonly Settings s;
    readonly Hub hub;
    readonly SpeakerEngine speakers;
    readonly StackPanel page = new() { MaxWidth = 640, Margin = new Thickness(28, 20, 28, 28) };
    readonly StackPanel devices = new(), perSpeaker = new();
    readonly DispatcherTimer soon = new() { Interval = TimeSpan.FromMilliseconds(120) };
    readonly TextBlock code = Ui.Text("", size: 22, bold: true), codeNote = Ui.Text("Type it on your phone in SoundBeam, under Settings", "Caption"), joinNote = Ui.Text("Type the code another of your devices shows, to add this PC to it.", "Caption"),
        syncNote = Ui.Text("", "Caption"), listenNote = Ui.Text("", "Caption"), recordNote = Ui.Text("", "Caption");
    readonly Button sync = new() { MinWidth = 84 }, record = new() { MinWidth = 84 };
    readonly ComboBox pair = new() { MinWidth = 200 };
    readonly CheckBox listen;
    readonly Border pairCard, firewallCard;
    readonly HashSet<string> opened = new();
    string shownDevices = "", shownSpeakers = "", shownPairs = "";
    bool filling, askingForNewCode;

    public SettingsWindow(Settings settings, Hub hub, SpeakerEngine speakers, Action quit)
    {
        s = settings;
        this.hub = hub;
        this.speakers = speakers;
        Title = "SoundBeam";
        Width = 720;
        Height = 760;
        MinWidth = 480;
        MinHeight = 400;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/SoundBeam;component/Assets/app.ico")); } catch (IOException) { }
        Content = new ScrollViewer { Content = page, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false };

        // ---- your devices
        Section("Your devices", "Phones and PCs with the same pair code belong together: speakers and headphones move between them, and each can change the other's volume. They talk to each other directly, encrypted. There's no account and no server.");
        var allow = new Button { Content = "Allow" };
        allow.Click += async (_, _) => { allow.IsEnabled = false; await Task.Run(Firewall.AddRule); allow.IsEnabled = true; CheckFirewall(); };
        firewallCard = Row("\uE83D", "Let your devices reach this PC", Ui.Text("Windows Firewall keeps your phone and your speakers out. This lets them in, on your own network only.", "Caption"), allow);
        firewallCard.Visibility = Visibility.Collapsed;
        var copy = Ui.IconButton("\uE8C8", "Copy", () => { try { Clipboard.SetDataObject(Ui.Secret(s.Code), copy: true); } catch (System.Runtime.InteropServices.ExternalException) { } });
        Row("\uE8D7", "Pair code", codeNote, Across(code, copy, Ui.IconButton("\uE72C", "Make a new code", NewCode)));
        var box = new TextBox { Width = 170, CharacterCasing = CharacterCasing.Upper, MaxLength = 20, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(box, "Pair code of your other device");
        var join = new Button { Content = "Join", Margin = new Thickness(8, 0, 0, 0) };
        join.Click += (_, _) => Join(box);
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) Join(box); };
        Row("\uE836", "Join another device", joinNote, Across(box, join));
        page.Children.Add(devices);

        // ---- headphones
        Section("Headphones");
        Row("\uE7F6", "Follow me", Ui.Text("Play something here and your headphones come to this PC; play on your phone and they go there. Calls come first.", "Caption"),
            Toggle("Headphones follow me", s.Auto, on => { s.Auto = on; Save(); }));
        AutomationProperties.SetName(pair, "Headphones that follow you");
        pair.SelectionChanged += (_, _) => { if (!filling && pair.SelectedItem is ComboBoxItem { Tag: string mac }) { s.HeadsetMac = mac; Save(); } };
        pairCard = Row("\uE702", "Which headphones", Ui.Text("The pair that follows you", "Caption"), pair);

        // ---- speakers
        Section("Speakers");
        Row("\uE7F5", "Ask before moving a speaker", Ui.Text("When your phone plays on it, tap twice to move it to this PC", "Caption"),
            Toggle("Ask before moving a speaker", s.Speakers.AskBeforeMoving, on => { s.Speakers.AskBeforeMoving = on; Save(); }));
        sync.Click += (_, _) => { if (speakers.Syncing) speakers.CancelSync(); else speakers.SyncSpeakers(); };
        Row("\uE8FD", "Play in step", syncNote, sync);
        page.Children.Add(perSpeaker);
        var ahead = new Slider { Minimum = 250, Maximum = 4000, Width = 180, SmallChange = 50, LargeChange = 250, TickFrequency = 50, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, Value = s.Speakers.AirPlayBufferMs };
        var aheadNote = Ui.Text("", "Caption");
        void Ahead() => aheadNote.Text = $"{ahead.Value / 1000:0.0#} s ahead. Shorter reacts faster, longer survives weak Wi-Fi. Counts from the next time it plays.";
        Ahead();
        ahead.ValueChanged += (_, _) => { Ahead(); speakers.SetAirPlayBuffer((int)ahead.Value); };
        AutomationProperties.SetName(ahead, "AirPlay buffer");
        Row("\uE916", "AirPlay buffer", aheadNote, ahead);

        // ---- sound
        Section("Equalizer", "For everything SoundBeam plays on speakers.");
        page.Children.Add(Eq());

        // ---- extras
        Section("More");
        listen = Toggle("Listen in a browser", speakers.Listening, speakers.SetListen);
        Row("\uE774", "Listen in a browser", listenNote, listen);
        record.Click += (_, _) => speakers.ToggleRecording();
        Row("\uE7C8", "Record", recordNote, record);

        // ---- this PC
        Section("This PC");
        var name = new TextBox { Text = s.Name, Width = 220, MaxLength = 40, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(name, "Name of this PC");
        void Rename()
        {
            string n = string.IsNullOrWhiteSpace(name.Text) ? Environment.MachineName : name.Text.Trim();
            if (n == s.Name) return;
            s.Name = n;
            Save();
            hub.NameChanged();
        }
        name.LostFocus += (_, _) => Rename();
        name.KeyDown += (_, e) => { if (e.Key == Key.Enter) Rename(); };
        Row("\uE7F8", "Name", Ui.Text("What your other devices and speakers call it", "Caption"), name);
        Row("\uE768", "Start with Windows", Ui.Text("Waits in the tray, and does nothing until you need it", "Caption"), Toggle("Start with Windows", AutoStart.Enabled, on => AutoStart.Enabled = on));
        var foot = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
        foreach (var (text, click) in new (string, Action)[] { ("Log", () => Open(Log.Dir)), ("Project page", () => Open(ProjectUrl)), ("Quit SoundBeam", quit) })
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) => click();
            foot.Children.Add(b);
        }
        foot.Children.Add(new TextBlock { Text = $"SoundBeam {typeof(App).Assembly.GetName().Version?.ToString(3)}", VerticalAlignment = VerticalAlignment.Center, Opacity = 0.7, Margin = new Thickness(8, 0, 0, 0) });
        page.Children.Add(foot);

        soon.Tick += (_, _) => { soon.Stop(); Refresh(); };
        hub.Changed += Later;
        speakers.Changed += Later;
        Loaded += (_, _) => { hub.Watch(true); speakers.Watch(true); speakers.SearchIfOld(); CheckFirewall(); };
        Activated += (_, _) => { if (firewallCard.Visibility == Visibility.Visible) CheckFirewall(); }; // Windows' own question was answered
        Closed += (_, _) => { hub.Changed -= Later; speakers.Changed -= Later; hub.Watch(false); speakers.Watch(false); };
        Refresh();
    }

    void Later() => Dispatcher.BeginInvoke(() => soon.IsEnabled = true);
    void Save() => Task.Run(() => s.Save());
    static void Open(string target) { try { Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }); } catch (Exception e) { Log.Write("open: " + e.Message); } }

    // ------------------------------------------------------------------------------------------ building

    void Section(string title, string? text = null)
    {
        page.Children.Add(Ui.Text(title, size: 18, bold: true, margin: new Thickness(2, page.Children.Count == 0 ? 0 : 26, 0, text == null ? 10 : 4)));
        if (text != null) page.Children.Add(Ui.Text(text, "Caption", margin: new Thickness(2, 0, 0, 10)));
    }

    static StackPanel Across(params UIElement[] parts)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var x in parts) p.Children.Add(x);
        return p;
    }

    Border Row(string glyph, string title, TextBlock note, UIElement control, Panel? into = null)
    {
        var icon = Ui.Glyph(glyph, 18);
        icon.Margin = new Thickness(2, 0, 16, 0);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 16, 0), Children = { Ui.Text(title), note } };
        var g = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto } }, Children = { icon, words, control } };
        Grid.SetColumn(words, 1);
        Grid.SetColumn(control, 2);
        if (control is FrameworkElement f) f.VerticalAlignment = VerticalAlignment.Center;
        var card = Ui.Styled(new Border { Child = g }, "Card");
        (into ?? page).Children.Add(card);
        return card;
    }

    static CheckBox Toggle(string name, bool on, Action<bool> set)
    {
        var t = Ui.Styled(new CheckBox { IsChecked = on }, "Toggle");
        AutomationProperties.SetName(t, name);
        t.Click += (_, _) => set(t.IsChecked == true);
        return t;
    }

    Border Eq()
    {
        var bands = new List<Slider>();
        var preset = new ComboBox { MinWidth = 160, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetName(preset, "Equalizer preset");
        foreach (var (name, _) in Equalizer.Presets) preset.Items.Add(name);
        preset.Items.Add("Custom");
        var row = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Margin = new Thickness(0, 14, 0, 0) };
        bool busy = true;
        void Pick()
        {
            busy = true;
            int i = Equalizer.Presets.ToList().FindIndex(p => p.Gains.SequenceEqual(s.Speakers.Eq.Take(10)));
            preset.SelectedIndex = i >= 0 ? i : preset.Items.Count - 1;
            busy = false;
        }
        for (int i = 0; i < Equalizer.Freqs.Length; i++)
        {
            int f = Equalizer.Freqs[i];
            string label = f >= 1000 ? $"{f / 1000}k" : f.ToString();
            var b = new Slider
            {
                Orientation = Orientation.Vertical, Height = 130, Minimum = -Equalizer.MaxDb, Maximum = Equalizer.MaxDb, SmallChange = 0.5, LargeChange = 3, TickFrequency = 0.5,
                IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, HorizontalAlignment = HorizontalAlignment.Center, Value = i < s.Speakers.Eq.Length ? s.Speakers.Eq[i] : 0,
            };
            AutomationProperties.SetName(b, label + " Hz");
            b.ValueChanged += (_, _) => { if (busy) return; speakers.SetEq(bands.Select(x => (float)x.Value).ToArray()); Pick(); };
            bands.Add(b);
            row.Children.Add(new StackPanel { Children = { b, new TextBlock { Text = label, FontSize = 12, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) } } });
        }
        preset.SelectionChanged += (_, _) =>
        {
            if (busy || preset.SelectedIndex < 0 || preset.SelectedIndex >= Equalizer.Presets.Count) return;
            busy = true;
            float[] gains = Equalizer.Presets[preset.SelectedIndex].Gains;
            for (int i = 0; i < bands.Count; i++) bands[i].Value = gains[i];
            busy = false;
            speakers.SetEq(gains);
        };
        Pick();
        return Ui.Styled(new Border { Child = new StackPanel { Children = { preset, row } } }, "Card");
    }

    // ------------------------------------------------------------------------------------------ what changes

    void Join(TextBox box)
    {
        string c = Proto.NormalizeCode(box.Text), own = Proto.NormalizeCode(s.Code);
        if (c.Length < 8) { joinNote.Text = "That code is too short. Pair codes look like K7Q2-M9XP-4HDT."; return; }
        if (c == own) { joinNote.Text = "That's already this PC's code."; return; }
        box.Text = "";
        joinNote.Text = "Joined. Your devices with this code show up below within a few seconds, when they're on the same Wi-Fi.";
        Use(string.Join("-", c.Chunk(4).Select(x => new string(x))));
    }

    /// <summary>For when somebody has seen the code. With other devices around it asks first: click again to do it.</summary>
    void NewCode()
    {
        askingForNewCode = !askingForNewCode && hub.Peers.Count > 0;
        codeNote.Text = askingForNewCode
            ? "Make a new one? Your other devices are apart from this PC until you type it there too. Click again to make it."
            : "That's the new one. Type it on your phone in SoundBeam, under Settings.";
        if (!askingForNewCode) Use(Settings.NewCode());
    }

    void Use(string newCode)
    {
        s.Code = newCode;
        Save();
        Task.Run(hub.CodeChanged); // making the keys takes a moment
        Refresh();
    }

    async void CheckFirewall()
    {
        bool ok = await Task.Run(Firewall.LetsIn);
        firewallCard.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
    }

    void Refresh()
    {
        code.Text = s.Code;
        ShowDevices();
        ShowPairs();
        int n = speakers.Syncing ? 0 : speakers.SyncableCount;
        sync.Content = speakers.Syncing ? "Stop" : "Start";
        sync.IsEnabled = speakers.Syncing || n >= 2;
        syncNote.Text = speakers.SyncText ?? (n >= 2
            ? $"Plays three short chirps on each speaker and listens with this PC's microphone, then lines them up. Keep this PC in the room. About {speakers.SyncSeconds} seconds."
            : "For two or more speakers that play together: lines them up by ear, with this PC's microphone.");
        ShowSpeakers();
        listen.IsChecked = speakers.Listening;
        var urls = speakers.ListenUrls;
        listenNote.Text = urls.Count > 0 ? string.Join("\n", urls) : "Makes a link for a browser or VLC on your Wi-Fi. Anyone you give it to can listen; it's a new one every time.";
        var rec = speakers.Recording;
        record.Content = rec != null ? "Stop" : "Record";
        recordNote.Text = rec != null ? "Recording what this PC plays…" : speakers.Notice is { } x && x.Contains("ecord") ? x : "Saves what this PC plays as a WAV file in Music\\SoundBeam";
    }

    void ShowDevices()
    {
        var all = hub.Peers;
        string now = string.Join("|", all.Select(p => $"{p.Id}{p.Name}{p.Here}{string.Join(",", p.Speakers.Select(x => x.Name))}")) + hub.ClockOff;
        if (now == shownDevices && devices.Children.Count > 0) return;
        shownDevices = now;
        devices.Children.Clear();
        foreach (var p in all)
        {
            var forget = Ui.IconButton("\uE74D", $"Forget {p.Name}", () => hub.Forget(p.Id), 14);
            string note = !p.Here ? "Not on this Wi-Fi right now" : p.Speakers.Count > 0 ? "Here, plays on " + string.Join(", ", p.Speakers.Select(x => x.Name)) : "Here";
            Row(p.IsPhone ? "\uE8EA" : "\uE7F8", p.Name, Ui.Text(note, "Caption"), forget, devices);
        }
        if (hub.ClockOff is { } off)
            devices.Children.Add(Ui.Text($"One of your devices has the wrong time, by {Math.Abs(off.TotalMinutes):0} minutes, so this PC doesn't trust its messages. Set its clock to automatic.", "Caption", margin: new Thickness(2, 6, 0, 0)));
        else if (all.Count == 0) devices.Children.Add(Ui.Text("No other devices yet. Get SoundBeam on your phone and type the code there.", "Caption", margin: new Thickness(2, 6, 0, 0)));
    }

    void ShowPairs()
    {
        var worn = hub.Headsets.Where(h => h.Worn).ToList();
        pairCard.Visibility = worn.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        string now = string.Join("|", worn.Select(h => h.Mac + h.Name)) + hub.Following?.Mac;
        if (now == shownPairs) return;
        shownPairs = now;
        filling = true;
        pair.Items.Clear();
        foreach (var h in worn) pair.Items.Add(new ComboBoxItem { Content = h.Name, Tag = h.Mac, IsSelected = h.Mac == hub.Following?.Mac });
        filling = false;
    }

    /// <summary>Each speaker's connection and delay, folded away until it's clicked.</summary>
    void ShowSpeakers()
    {
        var all = speakers.List();
        string now = string.Join("|", all.Select(v => $"{v.Id}{v.Name}{v.ViaId}{v.Ways.Count}{v.Kind}")) + string.Join(",", opened);
        if (now == shownSpeakers) return;
        shownSpeakers = now;
        perSpeaker.Children.Clear();
        foreach (var v in all)
        {
            bool isOpen = opened.Contains(v.Id);
            var more = Ui.IconButton(isOpen ? "\uE70E" : "\uE70D", $"Options of {v.Name}", () => { if (!opened.Remove(v.Id)) opened.Add(v.Id); ShowSpeakers(); }, 12);
            var card = Row(v.IsPhone ? "\uE8EA" : v.IsTv ? "\uE7F4" : "\uE7F5", v.Name, Ui.Text(v.Kind + (v.DelayMs > 0 ? $", {v.DelayMs} ms later" : ""), "Caption"), more, perSpeaker);
            if (!isOpen) continue;
            var ways = new ComboBox { MinWidth = 180 };
            AutomationProperties.SetName(ways, "Connection of " + v.Name);
            foreach (var (id, title) in v.Ways) ways.Items.Add(new ComboBoxItem { Content = title, Tag = id, IsSelected = id == v.ViaId });
            ways.SelectionChanged += (_, _) => { if (ways.SelectedItem is ComboBoxItem { Tag: string id }) Task.Run(() => speakers.SetVia(v.Id, id)); };
            var delay = new Slider { Minimum = 0, Maximum = 3000, Width = 220, SmallChange = 10, LargeChange = 100, TickFrequency = 10, IsSnapToTickEnabled = true, IsMoveToPointEnabled = true, Value = v.DelayMs, VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(delay, "Delay of " + v.Name);
            var ms = Ui.Text($"{v.DelayMs} ms", "Caption", margin: new Thickness(10, 0, 0, 0));
            ms.VerticalAlignment = VerticalAlignment.Center;
            delay.ValueChanged += (_, _) => { ms.Text = $"{delay.Value:0} ms"; int to = (int)delay.Value; Task.Run(() => speakers.SetDelay(v.Id, to)); };
            var top = (Grid)card.Child;
            card.Child = null;
            card.Child = new StackPanel
            {
                Children =
                {
                    top,
                    new WrapPanel
                    {
                        Margin = new Thickness(36, 12, 0, 0),
                        Children = { new StackPanel { Margin = new Thickness(0, 0, 28, 0), Children = { Ui.Text("Connection", "Caption", margin: new Thickness(0, 0, 0, 4)), ways } }, new StackPanel { Children = { Ui.Text("Delay, to line it up with the others", "Caption", margin: new Thickness(0, 0, 0, 4)), Across(delay, ms) } } },
                    },
                },
            };
        }
    }

    /// <summary>For the made-up pictures.</summary>
    internal void OpenFirst() { if (speakers.List().FirstOrDefault() is { } v) { opened.Add(v.Id); ShowSpeakers(); } }
}
