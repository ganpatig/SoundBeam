using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;

namespace SoundBeam;

public sealed class Settings
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Name { get; set; } = Environment.MachineName;
    public string Code { get; set; } = NewCode();
    /// <summary>The headphones that follow you, when it isn't the pair in use anyway.</summary>
    public string? HeadsetMac { get; set; }
    /// <summary>Headphones come to this PC when something plays here, and go when another of your devices plays.</summary>
    public bool Auto { get; set; } = true;
    public bool FirewallAsked { get; set; }
    /// <summary>Devices met before (id -> name, platform), so their Bluetooth beacons are recognised right away.</summary>
    public ConcurrentDictionary<string, KnownPeer> KnownPeers { get; set; } = new();
    /// <summary>Headphones (MACs) that were heard announcing themselves over Bluetooth LE, so no blind tries are needed.</summary>
    public HashSet<string> AnnouncingHeadsets { get; set; } = new();
    /// <summary>Playing this PC's sound on network speakers.</summary>
    public SpeakerSettings Speakers { get; set; } = new();
    static string FilePath => FileOverride ?? Path.Combine(Log.Dir, "settings.json");

    /// <summary>For the silent self-checks: a settings file of their own, so yours stays as it is.</summary>
    internal static string? FileOverride;

    /// <summary>12 characters from an alphabet without look-alikes (0/O, 1/I), shown as XXXX-XXXX-XXXX. Older codes have 8.</summary>
    public static string NewCode()
    {
        const string abc = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        var c = new char[12];
        for (int i = 0; i < c.Length; i++) c[i] = abc[RandomNumberGenerator.GetInt32(abc.Length)];
        return new string(c, 0, 4) + "-" + new string(c, 4, 4) + "-" + new string(c, 8, 4);
    }

    public static Settings Load() => Load(FilePath);

    internal static Settings Load(string path)
    {
        for (int i = 0; File.Exists(path); i++)
        {
            try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(path)) ?? new(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && i < 100) { Thread.Sleep(100); } // a virus scanner or a backup has it for a moment
            catch (Exception e)
            {
                // Your pair code is in there: it's put aside, not written over
                Log.Write("settings: " + e.Message);
                try { File.Move(path, path + ".unreadable", overwrite: true); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
                break;
            }
        }
        var s = new Settings();
        s.Save();
        return s;
    }

    static readonly object saving = new();
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    static long made, written;

    /// <summary>Writes the file (from any thread; speaker changes save from background threads).</summary>
    /// <param name="steady">Held while the settings are read, not while the disk writes: nobody waits for the disk.</param>
    public void Save(object? steady = null)
    {
        string json;
        long number;
        lock (steady ?? new object())
        {
            number = Interlocked.Increment(ref made);
            // A list changing on another thread mid-way: take it again
            try { json = JsonSerializer.Serialize(this, Indented); }
            catch (InvalidOperationException) { json = JsonSerializer.Serialize(this, Indented); }
        }
        lock (saving)
        {
            if (number < written) return; // a newer one was quicker
            written = number;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json);
                File.Move(tmp, FilePath, overwrite: true);
            }
            // A virus scanner or a backup holds the file for a moment: the next change saves again
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("settings: " + e.Message); }
        }
    }
}

public sealed class SpeakerSettings
{
    /// <summary>The speakers seen before, so the list is there at once.</summary>
    public List<Speakers.Discovery.KnownWay> Known { get; set; } = new();
    /// <summary>When this PC last played on a speaker (by its id): the ones used lately come first.</summary>
    public Dictionary<string, DateTime> Used { get; set; } = new();
    public Dictionary<string, int> Volumes { get; set; } = new();
    public Dictionary<string, int> DelaysMs { get; set; } = new();
    /// <summary>The connection type picked for a speaker (its device id), when not the best one.</summary>
    public Dictionary<string, string> Via { get; set; } = new();
    public float[] Eq { get; set; } = new float[10];
    /// <summary>How far ahead AirPlay audio is sent: quicker response or smoother playback.</summary>
    public int AirPlayBufferMs { get; set; } = 500;
    /// <summary>Playing on a speaker another of your devices uses asks first, instead of moving it here right away.</summary>
    public bool AskBeforeMoving { get; set; }
    /// <summary>AirPlay 2 speakers (device ids) that only play over AirPlay 1.</summary>
    public HashSet<string> AirPlay1 { get; set; } = new();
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
    /// <summary>Where it was last heard on Wi-Fi.</summary>
    public string? Address { get; set; }
}
