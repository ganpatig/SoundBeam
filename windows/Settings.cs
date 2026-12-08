using System.Security.Cryptography;
using System.Text.Json;

namespace SoundBeam;

public sealed class Settings
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = Environment.MachineName;
    public string Code { get; set; } = NewCode();
    public string? HeadsetMac { get; set; }
    public bool Auto { get; set; } = true;
    public bool FirewallAsked { get; set; }
    /// <summary>Talk to nearby devices directly over Bluetooth LE when there's no shared network.</summary>
    public bool UseWifi { get; set; } = true;
    public bool UseBluetooth { get; set; } = true;
    /// <summary>Talk through the encrypted internet relay when devices are on different networks.</summary>
    public bool UseInternet { get; set; } = true;
    public string RelayServer { get; set; } = "https://ntfy.sh";
    /// <summary>Devices met before (id -> name, platform), so their Bluetooth beacons are recognised right away.</summary>
    public Dictionary<string, KnownPeer> KnownPeers { get; set; } = new();
    /// <summary>Headphones (MACs) that were heard announcing themselves over Bluetooth LE, so no blind tries are needed.</summary>
    public HashSet<string> AnnouncingHeadsets { get; set; } = new();
    /// <summary>Playing this PC's sound on network speakers.</summary>
    public SpeakerSettings Speakers { get; set; } = new();
    /// <summary>The window's page last shown ("speakers", "headphones", "sound", "settings").</summary>
    public string? Page { get; set; }
    /// <summary>The pop-up's tab last shown ("headphones" or "speakers").</summary>
    public string? PopupTab { get; set; }

    static string FilePath => FileOverride ?? Path.Combine(Log.Dir, "settings.json");

    /// <summary>For the silent self-checks: a settings file of their own, so yours stays as it is.</summary>
    internal static string? FileOverride;

    /// <summary>8 characters from an alphabet without look-alikes (0/O, 1/I), shown as XXXX-XXXX.</summary>
    public static string NewCode()
    {
        const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var c = new char[8];
        for (int i = 0; i < 8; i++) c[i] = abc[RandomNumberGenerator.GetInt32(abc.Length)];
        return new string(c, 0, 4) + "-" + new string(c, 4, 4);
    }

    public static Settings Load()
    {
        try { if (File.Exists(FilePath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new(); }
        catch (Exception e) { Log.Write("settings: " + e.Message); }
        var s = new Settings();
        s.Save();
        return s;
    }

    static readonly object saving = new();
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Writes the file (from any thread; speaker changes save from background threads).</summary>
    public void Save()
    {
        lock (saving)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var tmp = FilePath + ".tmp";
            string json;
            // A list changing on another thread mid-way: take it again
            try { json = JsonSerializer.Serialize(this, Indented); }
            catch (InvalidOperationException) { json = JsonSerializer.Serialize(this, Indented); }
            File.WriteAllText(tmp, json);
            File.Move(tmp, FilePath, overwrite: true);
        }
    }
}

public sealed class SpeakerSettings
{
    /// <summary>Speakers switched on (ids: "net:" + address), with the names they had, for the list before a scan.</summary>
    public Dictionary<string, string> Selected { get; set; } = new();
    public Dictionary<string, int> Volumes { get; set; } = new();
    public Dictionary<string, int> DelaysMs { get; set; } = new();
    /// <summary>The connection type picked for a speaker (its device id), when not the best one.</summary>
    public Dictionary<string, string> Via { get; set; } = new();
    public float[] Eq { get; set; } = new float[10];
    /// <summary>How far ahead AirPlay audio is sent: quicker response or smoother playback.</summary>
    public int AirPlayBufferMs { get; set; } = 500;
    public bool ListenInBrowser { get; set; }
    /// <summary>This PC stays quiet while its sound plays on speakers.</summary>
    public bool MutePc { get; set; } = true;
    /// <summary>This PC's AirPlay identity: id and Ed25519 seed (hex).</summary>
    public string? AirPlayId { get; set; }
    public string? AirPlaySeed { get; set; }
    /// <summary>AirPlay receivers paired with a PIN: device id -> "accessory id|public key hex".</summary>
    public Dictionary<string, string> Pairings { get; set; } = new();
    /// <summary>This PC's own level and mute while SoundBeam keeps it quiet, to put back (also after a crash).</summary>
    public PcRestore? Restore { get; set; }
}

public sealed class PcRestore
{
    public string DeviceId { get; set; } = "";
    public float Level { get; set; }
    public bool Muted { get; set; }
}

public sealed class KnownPeer
{
    public string Name { get; set; } = "";
    public string Plat { get; set; } = "";
}
