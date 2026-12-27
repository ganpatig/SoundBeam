using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace SoundBeam;

/// <summary>Small pieces every window is put together from.</summary>
static class Ui
{
    public static Brush Brush(FrameworkElement e, string name) => e.TryFindResource(name) as Brush ?? Brushes.Gray;

    public static T Styled<T>(T e, string style) where T : FrameworkElement
    {
        e.SetResourceReference(FrameworkElement.StyleProperty, style);
        return e;
    }

    public static TextBlock Text(string text, string style = "Body", double size = 0, bool bold = false, Thickness margin = default)
    {
        var t = Styled(new TextBlock { Text = text, Margin = margin }, style);
        if (size > 0) t.FontSize = size;
        if (bold) t.FontWeight = FontWeights.SemiBold;
        return t;
    }

    public static TextBlock Glyph(string glyph, double size = 16)
    {
        var t = Styled(new TextBlock { Text = glyph, HorizontalAlignment = HorizontalAlignment.Center }, "Icon");
        t.FontSize = size;
        return t;
    }

    public static Button IconButton(string glyph, string name, Action click, double size = 16)
    {
        var b = Styled(new Button { Content = Glyph(glyph, size), ToolTip = name }, "SubtleButton");
        AutomationProperties.SetName(b, name);
        b.Click += (_, _) => click();
        return b;
    }

    /// <summary>For the clipboard, but neither for its history (Win+V) nor for your other PCs: as password managers do it.</summary>
    public static DataObject Secret(string text)
    {
        var d = new DataObject(DataFormats.UnicodeText, text);
        foreach (string no in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            d.SetData(no, new MemoryStream(new byte[4])); // the number 0
        return d;
    }

    public static void Fade(UIElement e, double to, int ms = 140) => e.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms)));

    public static string GlyphFor(PlaceKind k) => k switch
    {
        PlaceKind.Pc => "\uE7F8", PlaceKind.Headphones => "\uE7F6", PlaceKind.Display => "\uE7F4", PlaceKind.Tv => "\uE7F4", PlaceKind.Phone => "\uE8EA", _ => "\uE7F5",
    };

    public static string VolumeGlyph(int v) => v == 0 ? "\uE74F" : v < 34 ? "\uE993" : v < 67 ? "\uE994" : "\uE995";
}

/// <summary>
/// A volume slider like the ones on a phone: a thick bar that fills up. Click or drag anywhere on it, turn the mouse
/// wheel over it, or use the arrow keys.
/// </summary>
sealed class VolumeBar : RangeBase
{
    static readonly DependencyProperty ShownProperty = DependencyProperty.Register("Shown", typeof(double), typeof(VolumeBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>The user moved it.</summary>
    public event Action<int>? Moved;

    public VolumeBar()
    {
        Minimum = 0;
        Maximum = 100;
        SmallChange = 2;
        LargeChange = 10;
        Height = 26;
        Focusable = true;
        Cursor = Cursors.Hand;
        FocusVisualStyle = null;
        SnapsToDevicePixels = true;
        ValueChanged += (_, _) => Glide();
        IsKeyboardFocusedChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>Under the user's finger: what others say about the volume waits.</summary>
    public bool Held => IsMouseCaptured;
    /// <summary>It belongs to another of your devices: quieter colours.</summary>
    public bool Dim { get; set; }

    /// <summary>A change from elsewhere (keys, the speaker's own buttons) slides there; the user's own is there at once.</summary>
    void Glide() => BeginAnimation(ShownProperty, new DoubleAnimation(Value, TimeSpan.FromMilliseconds(IsMouseCaptured || !IsVisible ? 0 : 110)));

    public void Show(int v)
    {
        if (!Held && Math.Abs(Value - v) >= 1) Value = v;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, r = h / 2, v = (double)GetValue(ShownProperty);
        if (w <= 0) return;
        var all = new Rect(0, 0, w, h);
        dc.DrawRoundedRectangle(Ui.Brush(this, "ControlAltFillColorTertiaryBrush"), null, all, r, r);
        dc.PushClip(new RectangleGeometry(all, r, r));
        dc.DrawRectangle(Ui.Brush(this, Dim ? "ControlStrongFillColorDefaultBrush" : "AccentFillColorDefaultBrush"), null, new Rect(0, 0, w * v / 100, h));
        dc.Pop();
        bool covered = w * v / 100 > 30;
        var icon = new FormattedText(Ui.VolumeGlyph((int)Math.Round(v)), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe Fluent Icons, Segoe MDL2 Assets"), 14, Ui.Brush(this, covered ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(icon, new Point(10, (h - icon.Height) / 2));
        if (IsKeyboardFocused) dc.DrawRoundedRectangle(null, new Pen(Ui.Brush(this, "FocusStrokeColorOuterBrush"), 2), new Rect(1, 1, w - 2, h - 2), r, r);
    }

    void Move(double v)
    {
        v = Math.Round(Math.Clamp(v, 0, 100));
        if (v == Value) return;
        Value = v;
        Moved?.Invoke((int)v);
    }

    void To(MouseEventArgs e) => Move(e.GetPosition(this).X / Math.Max(1, ActualWidth) * 100);

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e) { CaptureMouse(); To(e); e.Handled = true; }
    protected override void OnMouseMove(MouseEventArgs e) { if (IsMouseCaptured) To(e); }
    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e) { ReleaseMouseCapture(); e.Handled = true; }
    protected override void OnMouseWheel(MouseWheelEventArgs e) { Move(Value + Math.Sign(e.Delta) * SmallChange); e.Handled = true; }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        double? to = e.Key switch
        {
            Key.Right => Value + SmallChange, Key.Left => Value - SmallChange, Key.PageUp => Value + LargeChange, Key.PageDown => Value - LargeChange,
            Key.Home => 0, Key.End => 100, _ => null,
        };
        if (to is not { } v) return;
        Move(v);
        e.Handled = true;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(VolumeBar b) : RangeBaseAutomationPeer(b)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Slider;
        protected override string GetClassNameCore() => "Slider";
    }
}

/// <summary>A turning arc: something is on its way. It only turns while it can be seen.</summary>
sealed class Spinner : FrameworkElement
{
    readonly RotateTransform turn = new();

    public Spinner(double size = 20)
    {
        Width = Height = size;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = turn;
        IsVisibleChanged += (_, _) => turn.BeginAnimation(RotateTransform.AngleProperty,
            IsVisible ? new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever } : null);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double r = Width / 2 - 1.5, c = Width / 2;
        var g = new StreamGeometry();
        using (var x = g.Open())
        {
            x.BeginFigure(new Point(c, c - r), false, false);
            x.ArcTo(new Point(c - r, c), new Size(r, r), 0, true, SweepDirection.Clockwise, true, false);
        }
        dc.DrawGeometry(null, new Pen(Ui.Brush(this, "AccentFillColorDefaultBrush"), 2.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
    }
}

/// <summary>One place in the list: tap it to play there. Its volume shows while something plays there.</summary>
sealed class PlaceRow : Border
{
    readonly Border circle = new() { Width = 40, Height = 40, CornerRadius = new CornerRadius(20) };
    readonly TextBlock icon = Ui.Glyph("", 18), name = Ui.Text("", size: 14), note = Ui.Text("", "Caption"), mark = Ui.Glyph("", 12);
    readonly Border button = new() { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center };
    readonly Spinner spinner = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3) };
    readonly VolumeBar volume = new() { Margin = new Thickness(0, 10, 0, 2) };
    Place place = null!;
    bool asking, others;

    public event Action<Place>? Chosen, Toggled;
    public event Action<Place, int>? VolumeMoved;
    /// <summary>A speaker another device of yours plays on: ask before moving it here.</summary>
    public Func<bool> AskFirst = () => false;

    public PlaceRow()
    {
        CornerRadius = new CornerRadius(10);
        Padding = new Thickness(10, 9, 12, 9);
        Margin = new Thickness(0, 0, 0, 2);
        Background = Brushes.Transparent;
        Cursor = Cursors.Hand;
        Focusable = true;
        FocusVisualStyle = null;
        name.TextTrimming = note.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = note.TextWrapping = TextWrapping.NoWrap;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        circle.Child = icon;
        button.Child = mark;
        var words = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 10, 0), Children = { name, note } };
        var right = new Grid { Children = { button, spinner } };
        var top = new Grid { ColumnDefinitions = { new() { Width = GridLength.Auto }, new(), new() { Width = GridLength.Auto } }, Children = { circle, words, right } };
        Grid.SetColumn(words, 1);
        Grid.SetColumn(right, 2);
        Child = new StackPanel { Children = { top, volume } };
        MouseEnter += (_, _) => Paint();
        MouseLeave += (_, _) => { asking = false; Show(place, others); };
        MouseLeftButtonUp += (_, e) => { if (!volume.Held) Tap(); e.Handled = true; };
        KeyDown += (_, e) => { if (e.Key is Key.Enter or Key.Space && e.OriginalSource == this) { Tap(); e.Handled = true; } };
        IsKeyboardFocusedChanged += (_, _) => Paint();
        button.MouseLeftButtonUp += (_, e) => { e.Handled = true; if (place.CanJoin) Toggled?.Invoke(place); else Tap(); };
        volume.Moved += v => VolumeMoved?.Invoke(place, v);
    }

    void Tap()
    {
        if (place.On && !place.Problem) return;
        if (place.From != null && !asking && AskFirst())
        {
            asking = true;
            Show(place, others);
            return;
        }
        asking = false;
        Chosen?.Invoke(place);
    }

    /// <param name="others">Other speakers play: this one can join them.</param>
    public void Show(Place p, bool others)
    {
        place = p;
        this.others = others;
        if (p == null) return;
        icon.Text = Ui.GlyphFor(p.Kind);
        name.Text = p.Name;
        string? text = asking ? "Tap again to move it here" : p.Note;
        note.Text = text ?? "";
        note.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        note.SetResourceReference(TextBlock.ForegroundProperty, p.Problem ? "SystemFillColorCriticalBrush" : p.On || asking ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        name.FontWeight = p.On ? FontWeights.SemiBold : FontWeights.Normal;
        circle.SetResourceReference(BackgroundProperty, p.On ? "AccentFillColorDefaultBrush" : "ControlFillColorDefaultBrush");
        icon.SetResourceReference(TextBlock.ForegroundProperty, p.On ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
        spinner.Visibility = p.Busy ? Visibility.Visible : Visibility.Collapsed;
        bool join = !p.On && p.CanJoin && others && p.From == null;
        button.Visibility = !p.Busy && (p.On || join) ? Visibility.Visible : Visibility.Collapsed;
        mark.Text = p.On ? "\uE73E" : "\uE710";
        mark.SetResourceReference(TextBlock.ForegroundProperty, p.On ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
        button.SetResourceReference(BackgroundProperty, p.On ? "AccentFillColorDefaultBrush" : "ControlFillColorDefaultBrush");
        button.ToolTip = p.On ? p.CanJoin ? "Stop playing here" : null : "Play here too";
        volume.Dim = !p.On;
        volume.Visibility = p.Volume != null ? Visibility.Visible : Visibility.Collapsed;
        if (p.Volume is { } v) volume.Show(v);
        AutomationProperties.SetName(this, p.Name + (p.On ? ", playing" : "") + (text != null ? ", " + text : ""));
        AutomationProperties.SetName(volume, "Volume of " + p.Name);
        Paint();
    }

    void Paint() => SetResourceReference(BackgroundProperty, IsKeyboardFocused || IsMouseOver && !place.On ? "SubtleFillColorSecondaryBrush" : "SubtleFillColorTransparentBrush");

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    sealed class Peer(PlaceRow r) : FrameworkElementAutomationPeer(r), System.Windows.Automation.Provider.IInvokeProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Button;
        public override object? GetPattern(PatternInterface p) => p == PatternInterface.Invoke ? this : base.GetPattern(p);
        public void Invoke() => r.Dispatcher.BeginInvoke(r.Tap);
    }
}
