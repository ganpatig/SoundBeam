using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SoundBeam;

/// <summary>Asks for the code a speaker or TV shows on its screen the first time SoundBeam plays on it (AirPlay pairing).</summary>
sealed class PinWindow : Window
{
    readonly TextBox box = new() { FontSize = 20, MaxLength = 8, Margin = new Thickness(0, 12, 0, 0), HorizontalContentAlignment = HorizontalAlignment.Center };

    PinWindow(string speaker)
    {
        Title = "SoundBeam";
        Width = 360;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Topmost = true;
        ShowInTaskbar = true;
        var ok = new Button { Content = "Connect", IsDefault = true, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0) };
        if (Application.Current.TryFindResource("Accent") is Style accent) ok.Style = accent;
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
        ok.Click += (_, _) => { DialogResult = box.Text.Trim().Length > 0; };
        box.PreviewTextInput += (_, e) => e.Handled = !e.Text.All(char.IsDigit);
        AutomationPropertiesHelper(box, "Code");
        Content = new StackPanel
        {
            Margin = new Thickness(24),
            Children =
            {
                new TextBlock { Text = $"Connect to {speaker}", FontSize = 18, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = "Type the code it shows on its screen.", Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap },
                box,
                new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0), Children = { ok, cancel } },
            },
        };
        Loaded += (_, _) => { Activate(); Keyboard.Focus(box); };
    }

    static void AutomationPropertiesHelper(DependencyObject o, string name) => System.Windows.Automation.AutomationProperties.SetName(o, name);

    /// <summary>The code typed, or null when cancelled.</summary>
    public static string? Ask(string speaker)
    {
        var w = new PinWindow(speaker);
        return w.ShowDialog() == true ? w.box.Text.Trim() : null;
    }
}
