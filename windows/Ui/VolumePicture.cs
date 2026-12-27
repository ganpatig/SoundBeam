using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SoundBeam.Speakers;

namespace SoundBeam;

/// <summary>
/// What Windows shows for its own volume, for the speakers: at the bottom in the middle, for two seconds after a press
/// of a volume key. It never takes the keyboard, and clicks go through it.
/// </summary>
sealed class VolumePicture : Window
{
    readonly VolumeBar bar = new() { Width = 200, Height = 22, Focusable = false };
    readonly TextBlock name = Ui.Text("", "Caption"), number = Ui.Text("", size: 14, bold: true);
    readonly Border card;
    readonly DispatcherTimer hide = new() { Interval = TimeSpan.FromSeconds(2) };

    public VolumePicture()
    {
        Title = "Volume";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = ShowActivated = Focusable = false;
        Topmost = true;
        IsHitTestVisible = false;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap;
        name.MaxWidth = 200;
        name.Margin = new Thickness(2, 0, 0, 5);
        number.Width = 34;
        number.TextAlignment = TextAlignment.Right;
        number.VerticalAlignment = VerticalAlignment.Bottom;
        number.Margin = new Thickness(8, 0, 0, 2);
        card = new Border
        {
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16, 10, 16, 12), BorderThickness = new Thickness(1), Margin = new Thickness(8),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { new StackPanel { Children = { name, bar } }, number } },
        };
        card.SetResourceReference(Border.BackgroundProperty, "SolidBackgroundFillColorQuarternaryBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "SurfaceStrokeColorDefaultBrush");
        Content = card;
        hide.Tick += (_, _) => { hide.Stop(); Hide(); };
        SourceInitialized += (_, _) =>
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x08000000 /*no activate*/ | 0x80 /*not in Alt+Tab*/ | 0x20 /*clicks go through*/);
        };
    }

    public void Show(KeyPicture p)
    {
        Draw(p);
        if (!IsVisible)
        {
            Show();
            var a = SystemParameters.WorkArea;
            Left = a.Left + (a.Width - ActualWidth) / 2;
            Top = a.Bottom - ActualHeight - 4;
        }
        hide.Stop();
        hide.Start();
    }

    internal void Draw(KeyPicture p)
    {
        name.Text = p.Name;
        number.Text = p.Volume.ToString();
        bar.Show(p.Volume);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] static extern int SetWindowLong(IntPtr h, int i, int v);
}
