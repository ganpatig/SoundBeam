using System.Windows;
using System.Windows.Controls;
using SoundBeam.Speakers.Audio;

namespace SoundBeam;

/// <summary>The window's Sound page: the equalizer and the AirPlay buffer, for everything SoundBeam plays on speakers.</summary>
public partial class SoundPage : UserControl
{
    Speakers.SpeakerEngine speakers = null!;
    Settings s = null!;
    readonly List<Slider> eqSliders = new();
    bool updating;

    public SoundPage() => InitializeComponent();

    public void Attach(Speakers.SpeakerEngine engine, Settings settings)
    {
        speakers = engine;
        s = settings;
        updating = true;
        try
        {
            BufferSlider.Value = s.Speakers.AirPlayBufferMs;
            BufferText.Text = $"{s.Speakers.AirPlayBufferMs / 1000.0:0.0#} s";
            foreach (var (name, _) in Equalizer.Presets) EqPreset.Items.Add(name);
            EqPreset.Items.Add("Custom");
            for (int i = 0; i < Equalizer.Freqs.Length; i++)
            {
                int f = Equalizer.Freqs[i];
                var slider = new Slider
                {
                    Orientation = Orientation.Vertical, Height = 140, Minimum = -Equalizer.MaxDb, Maximum = Equalizer.MaxDb,
                    SmallChange = 0.5, LargeChange = 3, TickFrequency = 0.5, IsSnapToTickEnabled = true, HorizontalAlignment = HorizontalAlignment.Center,
                    Value = i < s.Speakers.Eq.Length ? s.Speakers.Eq[i] : 0, IsMoveToPointEnabled = true,
                };
                string label = f >= 1000 ? $"{f / 1000}k" : f.ToString();
                System.Windows.Automation.AutomationProperties.SetName(slider, $"{label} Hz");
                slider.ToolTip = $"{label} Hz";
                slider.ValueChanged += (_, _) => { if (!updating) EqChanged(); };
                eqSliders.Add(slider);
                EqBands.Children.Add(new StackPanel
                {
                    Children = { slider, new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0), Style = (Style)FindResource("Caption") } },
                });
            }
            SelectPreset();
        }
        finally { updating = false; }
    }

    public void Refresh() => ResetBtn.IsEnabled = s.Speakers.Eq.Any(g => g != 0);

    void SelectPreset()
    {
        var gains = s.Speakers.Eq;
        int i = Equalizer.Presets.ToList().FindIndex(p => p.Gains.SequenceEqual(gains.Take(10)));
        EqPreset.SelectedIndex = i >= 0 ? i : EqPreset.Items.Count - 1;
        ResetBtn.IsEnabled = gains.Any(g => g != 0);
    }

    void EqChanged()
    {
        speakers.SetEq(eqSliders.Select(x => (float)x.Value).ToArray());
        updating = true;
        try { SelectPreset(); } finally { updating = false; }
    }

    void Apply(float[] gains)
    {
        updating = true;
        try { for (int i = 0; i < eqSliders.Count; i++) eqSliders[i].Value = gains[i]; }
        finally { updating = false; }
        speakers.SetEq(gains);
        updating = true;
        try { SelectPreset(); } finally { updating = false; }
    }

    void EqPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (updating || EqPreset.SelectedIndex < 0 || EqPreset.SelectedIndex >= Equalizer.Presets.Count) return;
        Apply(Equalizer.Presets[EqPreset.SelectedIndex].Gains);
    }

    void Reset_Click(object sender, RoutedEventArgs e) => Apply(new float[Equalizer.Freqs.Length]);

    void Buffer_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (BufferText == null) return; // still loading
        int ms = (int)Math.Round(BufferSlider.Value / 50) * 50;
        BufferText.Text = $"{ms / 1000.0:0.0#} s";
        if (!updating) speakers.SetAirPlayBuffer(ms);
    }
}
