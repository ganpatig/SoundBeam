namespace SoundBeam.Tests;

/// <summary>Which Bluetooth devices SoundBeam lists: every paired headphones or speaker, each once.</summary>
public class BluetoothListTests
{
    // Class of device as Windows recorded them on the development PC.
    const uint BudsPro3 = 0x240404; // audio/video: wearable headset
    const uint Move2 = 0x240414;    // audio/video: loudspeaker
    const string BudsMac = "02AB5C445566", Move2Mac = "02AB5C112233";

    [Theory]
    [InlineData(BudsPro3, true)]
    [InlineData(Move2, true)]
    [InlineData(0x240418u, true)]  // headphones
    [InlineData(0x5A020Cu, false)] // smartphone
    [InlineData(0x2A010Cu, false)] // laptop
    [InlineData(0x002580u, false)] // mouse
    [InlineData(0x000000u, false)] // Bluetooth LE-only device: no class
    public void AudioDevicesByClass(uint classOfDevice, bool audio) => Assert.Equal(audio, BtService.IsAudio(classOfDevice));

    [Fact]
    public void MacFromAddress() => Assert.Equal(Move2Mac, BtService.MacOf(0x02AB5C112233));

    /// <summary>The Move 2 had its audio switched off and nothing remembered it: it shows up from the paired list.</summary>
    [Fact]
    public void PairedSpeakerWithoutSoundOutputIsListed()
    {
        var buds = new Headset(BudsMac, "OnePlus Buds", false, ["filter"]);
        var list = BtAudio.Merge([buds], [], [(BudsMac, "OnePlus Buds"), (Move2Mac, "Move 2 (SONOS 2233)")], _ => "Bluetooth audio");
        Assert.Equal(new[] { BudsMac, Move2Mac }, list.Select(h => h.Mac));
        Assert.Same(buds, list[0]); // the one with sound outputs keeps its filters
        Assert.Equal("Move 2 (SONOS 2233)", list[1].Name);
        Assert.False(list[1].Connected);
        Assert.Empty(list[1].FilterIds);
    }

    [Fact]
    public void SwitchedOffDeviceIsListedOnceWithItsPairedName()
    {
        var only = Assert.Single(BtAudio.Merge([], [Move2Mac], [(Move2Mac, "Move 2 (SONOS 2233)")], _ => "Bluetooth audio"));
        Assert.Equal("Move 2 (SONOS 2233)", only.Name);
    }

    /// <summary>With Bluetooth off the paired list is empty, but headphones we switched off must stay, to take them back.</summary>
    [Fact]
    public void SwitchedOffDeviceStaysWithoutThePairedList()
    {
        var only = Assert.Single(BtAudio.Merge([], [Move2Mac], [], _ => "Move 2 (SONOS 2233)"));
        Assert.Equal(Move2Mac, only.Mac);
    }
}
