using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using SoundBeam.Speakers;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam;

/// <summary>
/// The one window that matters: what plays, and where. It opens from the tray icon, next to Windows' own volume
/// pop-up, and goes away when you click elsewhere. It only draws finished pictures (<see cref="Board"/>).
/// </summary>
sealed class PickerWindow : Window
{
    readonly Settings s;
    readonly Home home;
    readonly StackPanel list = new() { Margin = new Thickness(8, 0, 8, 0) };
    readonly Dictionary<string, PlaceRow> rows = new();
    readonly TextBlock title = Ui.Text("", size: 14, bold: true), artist = Ui.Text("", "Caption"), status = Ui.Text("", "Caption");
    readonly Border cover = new() { Width = 52, Height = 52, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 12, 0) };
    readonly Grid song;
    readonly Button play;
    readonly StackPanel all;
    readonly TranslateTransform slide = new();
    readonly Spinner searching = new(14) { Margin = new Thickness(0, 0, 8, 0), Visibility = Visibility.Collapsed };
    SongWatcher? songs;
    byte[]? shownCover;
    long closedAt;

    /// <summary>The gear was clicked.</summary>
    public event Action? SettingsWanted;

    public PickerWindow(Settings settings, Home home)
    {
        s = settings;
        this.home = home;
        Title = "SoundBeam";
        Width = 372;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Transparent;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new() { CaptionHeight = 0, ResizeBorderThickness = default, GlassFrameThickness = new Thickness(-1), UseAeroCaptionButtons = false });
        SourceInitialized += (_, _) => Win11.Style(new WindowInteropHelper(this).Handle, Win11.Acrylic);

        title.TextTrimming = artist.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = artist.TextWrapping = TextWrapping.NoWrap;
        play = Ui.IconButton("\uE769", "Play or pause", () => _ = Media.Command(RemoteAction.PlayPause), 18);
        var next = Ui.IconButton("\uE893", "Next", () => _ = Media.Command(RemoteAction.Next), 16);
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { title, artist } };
        song = new Grid
        {
            Margin = new Thickness(18, 16, 12, 4), Visibility = Visibility.Collapsed,
            ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto }, new() { Width = GridLength.Auto } },
            Children = { cover, words, play, next },
        };
        Grid.SetColumn(words, 1);
        Grid.SetColumn(play, 2);
        Grid.SetColumn(next, 3);
        var gear = Ui.IconButton("\uE713", "Settings", () => { Hide(); SettingsWanted?.Invoke(); });
        status.VerticalAlignment = VerticalAlignment.Center;
        var foot = new Grid
        {
            Margin = new Thickness(18, 6, 12, 10), ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto } },
            Children = { searching, status, gear },
        };
        Grid.SetColumn(status, 1);
        Grid.SetColumn(gear, 2);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 520, Focusable = false };
        all = new StackPanel { Children = { song, Ui.Text("Play on", size: 13, bold: true, margin: new Thickness(18, 14, 0, 8)), scroll, foot }, RenderTransform = slide };
        Content = all;

        Deactivated += (_, _) => Hide();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Hide(); };
        IsVisibleChanged += (_, _) => OnShown(IsVisible);
        home.Changed += b => Dispatcher.BeginInvoke(() => { if (IsVisible) Show(b); });
    }

    /// <summary>The tray icon was clicked: open, or close when it's open.</summary>
    public void Toggle()
    {
        // The click on the tray icon has already closed it
        if (IsVisible || Environment.TickCount64 - closedAt < 250) Hide();
        else Open();
    }

    public void Open()
    {
        Show(home.Board);
        base.Show();
        Place();
        Activate();
        SetForegroundWindow(new WindowInteropHelper(this).Handle);
    }

    void OnShown(bool on)
    {
        home.Open(on);
        if (on)
        {
            songs = new SongWatcher(n => Dispatcher.BeginInvoke(() => ShowSong(n)));
            all.Opacity = 0;
            Ui.Fade(all, 1, 120);
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(18, 0, TimeSpan.FromMilliseconds(200)) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        }
        else
        {
            closedAt = Environment.TickCount64;
            songs?.Dispose();
            songs = null;
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo i) { base.OnRenderSizeChanged(i); Place(); }

    /// <summary>Bottom right, above the taskbar.</summary>
    void Place()
    {
        var a = SystemParameters.WorkArea;
        Left = a.Right - ActualWidth - 12;
        Top = a.Bottom - ActualHeight - 12;
    }

    internal void Show(Board b)
    {
        bool others = b.Places.Any(p => p.On && p.CanJoin);
        foreach (string gone in rows.Keys.Where(k => !b.Places.Any(p => p.Id == k)).ToList())
        {
            list.Children.Remove(rows[gone]);
            rows.Remove(gone);
        }
        for (int i = 0; i < b.Places.Count; i++)
        {
            var p = b.Places[i];
            if (!rows.TryGetValue(p.Id, out var r))
            {
                rows[p.Id] = r = new PlaceRow { AskFirst = () => s.Speakers.AskBeforeMoving };
                r.Chosen += x => home.Play(x.Id);
                r.Toggled += x => home.Toggle(x.Id);
                r.VolumeMoved += (x, v) => home.SetVolume(x.Id, v);
                list.Children.Insert(Math.Min(i, list.Children.Count), r);
            }
            else if (list.Children.IndexOf(r) != i)
            {
                list.Children.Remove(r);
                list.Children.Insert(Math.Min(i, list.Children.Count), r);
            }
            r.Show(p, others);
        }
        searching.Visibility = b.Searching ? Visibility.Visible : Visibility.Collapsed;
        status.Text = b.Notice ?? (b.Searching ? "Looking for speakers…" : "");
    }

    internal void ShowSong(NowPlaying? n)
    {
        song.Visibility = n?.Title != null ? Visibility.Visible : Visibility.Collapsed;
        if (n?.Title == null) return;
        title.Text = n.Title;
        artist.Text = n.Artist ?? "";
        artist.Visibility = n.Artist == null ? Visibility.Collapsed : Visibility.Visible;
        ((TextBlock)play.Content).Text = n.Playing ? "\uE769" : "\uE768";
        cover.Visibility = n.ArtJpeg == null ? Visibility.Collapsed : Visibility.Visible;
        if (n.ArtJpeg == null || ReferenceEquals(n.ArtJpeg, shownCover)) return;
        shownCover = n.ArtJpeg;
        try
        {
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;
            img.DecodePixelHeight = 104;
            img.StreamSource = new MemoryStream(n.ArtJpeg);
            img.EndInit();
            cover.Background = new ImageBrush(img) { Stretch = Stretch.UniformToFill };
        }
        catch (Exception e) when (e is NotSupportedException or IOException) { cover.Visibility = Visibility.Collapsed; }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
}
