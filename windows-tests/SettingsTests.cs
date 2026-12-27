namespace SoundBeam.Tests;

/// <summary>What you set up survives an update and a bad moment.</summary>
public class SettingsTests
{
    /// <summary>As version 0.9.0 wrote it.</summary>
    const string From09 = """
        {
          "Id": "0123456789ab", "Name": "Desk PC", "Code": "ABCD-2345", "HeadsetMac": "A1B2C3D4E5F6", "Auto": false, "FirewallAsked": true,
          "UseWifi": false, "UseBluetooth": true, "UseInternet": false, "RelayServer": "https://ntfy.sh",
          "KnownPeers": { "fedcba987654": { "Name": "Phone", "Plat": "android" } }, "AnnouncingHeadsets": [ "A1B2C3D4E5F6" ],
          "Speakers": {
            "Selected": { "net:192.168.1.20": "Living Room" }, "Volumes": { "net:192.168.1.20": 34 }, "DelaysMs": { "net:192.168.1.21": 120 }, "Via": { "net:192.168.1.20": "airplay:LR" },
            "Eq": [ 6, 5, 4, 2, 0, 0, 0, 0, 0, 0 ], "AirPlayBufferMs": 750, "ListenInBrowser": false, "AskBeforeMoving": true, "MutePc": true, "AirPlayId": "id", "AirPlaySeed": "seed",
            "Pairings": { "airplay:TV": "abc" }, "Restore": { "DeviceId": "x", "Level": 0.42, "Muted": false }
          },
          "Page": "headphones", "PopupTab": "speakers"
        }
        """;

    static string TempFile(string text)
    {
        string f = Path.Combine(Path.GetTempPath(), "soundbeam-settings-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        File.WriteAllText(f, text);
        return f;
    }

    static void Check(Settings s)
    {
        Assert.Equal(("0123456789ab", "Desk PC", "ABCD-2345", "A1B2C3D4E5F6"), (s.Id, s.Name, s.Code, s.HeadsetMac));
        Assert.Equal((false, true), (s.Auto, s.FirewallAsked));
        Assert.Equal(("Phone", "android", null), (s.KnownPeers["fedcba987654"].Name, s.KnownPeers["fedcba987654"].Plat, s.KnownPeers["fedcba987654"].Address));
        var p = s.Speakers;
        Assert.Equal((34, 120, "airplay:LR", 750, true, "abc"), (p.Volumes["net:192.168.1.20"], p.DelaysMs["net:192.168.1.21"], p.Via["net:192.168.1.20"], p.AirPlayBufferMs, p.AskBeforeMoving, p.Pairings["airplay:TV"]));
        Assert.Equal((6f, 0.42f), (p.Eq[0], p.Restore!.Level)); // the PC's own volume from before it played on a speaker
    }

    [Fact]
    public void AnUpdateFrom09KeepsThem()
    {
        string f = TempFile(From09);
        Check(Settings.Load(f));
        File.Delete(f);
    }

    [Fact]
    public void AFileInUseIsWaitedFor()
    {
        string f = TempFile(From09);
        var held = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Task.Delay(400).ContinueWith(_ => held.Dispose());
        Check(Settings.Load(f));
        File.Delete(f);
    }

    [Fact]
    public void ABrokenOneIsPutAside()
    {
        string half = From09[..300], f = TempFile(half);
        var s = Settings.Load(f);
        Assert.NotEqual("ABCD-2345", s.Code);
        Assert.Equal(14, s.Code.Length);
        Assert.Equal(half, File.ReadAllText(f + ".unreadable"));
        File.Delete(f + ".unreadable");
    }
}
