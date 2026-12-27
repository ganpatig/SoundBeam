using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SoundBeam;

/// <summary>
/// What your devices say to each other, byte for byte the same as on Android (Proto.kt). Everything is encrypted with
/// keys made from the pair code: someone else on the Wi-Fi, or near enough to hear the Bluetooth, sees random bytes.
/// <para>Wi-Fi: "SB3", 12 random bytes, then the JSON message sealed with AES-256-GCM.</para>
/// <para>
/// Bluetooth: an advertisement of 24 bytes, for a handoff where there's no shared Wi-Fi:
///   [0..4)   which devices it's for: a tag that changes every half hour, so nobody can follow a device around by it
///   [4..20)  one AES-128 block: sender (4 bytes of SHA-256 of its id), number (u16), kind, and 9 bytes for that kind
///   [20..24) signature over the rest and the current minute, so a recorded one is worth nothing later
/// Kinds (low nibble): 0 state, 1 want, 2 ok (letting go), 3 released, 4 busy (on a call), 5 who has the headphones?
///   flags: 0x10 force, 0x20 auto, 0x40 call, 0x80 connected (they have them too)
///   state: [0] bit 0 playing, bit 1 on a call; [1..4) the headphones connected there (hash)
///   else:  [0..4) for whom (0 = everyone); [4..6) request number; [6..9) headphones (hash)
/// </para>
/// </summary>
public static class Proto
{
    public const int BeaconSize = 24;
    public const ushort Company = 0xFFFF;
    static readonly byte[] Magic = "SB3"u8.ToArray();
    static readonly string[] Kinds = ["hello", "want", "ok", "released", "busy", "who"];

    // ------------------------------------------------------------------------------------------ keys

    /// <summary>
    /// Rounds of PBKDF2 between the pair code and the keys. Someone near can record a message and then try codes on
    /// their own computer until one opens it: this makes every try cost 600,000 times as much. It takes a PC about a
    /// tenth of a second, once.
    /// </summary>
    public const int KeyRounds = 600_000;

    static readonly Dictionary<string, byte[]> masters = new();

    public static string NormalizeCode(string code) => new(code.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());

    static byte[] MasterFor(string code)
    {
        code = NormalizeCode(code);
        lock (masters)
        {
            if (masters.TryGetValue(code, out var m)) return m;
            return masters[code] = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(code), "SoundBeam pair v2"u8.ToArray(), KeyRounds, HashAlgorithmName.SHA256, 32);
        }
    }

    /// <summary>A key of its own for each use of the pair code, so none gives away another.</summary>
    static byte[] SubKey(string code, string use) => HMACSHA256.HashData(MasterFor(code), Encoding.UTF8.GetBytes(use));

    public sealed class Keys(string code)
    {
        internal readonly byte[] Message = SubKey(code, "message 3"), Block = SubKey(code, "beacon 3")[..16],
            Sign = SubKey(code, "beacon signature 3"), Tag = SubKey(code, "beacon tag 3");
    }

    // ------------------------------------------------------------------------------------------ Wi-Fi

    public static byte[] Seal(Keys k, string json, byte[]? nonce = null)
    {
        byte[] text = Encoding.UTF8.GetBytes(json);
        nonce ??= RandomNumberGenerator.GetBytes(12);
        var packet = new byte[3 + 12 + text.Length + 16];
        Magic.CopyTo(packet, 0);
        nonce.CopyTo(packet, 3);
        using var gcm = new AesGcm(k.Message, 16);
        gcm.Encrypt(nonce, text, packet.AsSpan(15, text.Length), packet.AsSpan(15 + text.Length), Magic);
        return packet;
    }

    /// <summary>The message, or null when it isn't from one of your devices or was changed on the way.</summary>
    public static string? Open(Keys k, ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 3 + 12 + 16 + 2 || !packet[..3].SequenceEqual(Magic)) return null;
        var text = new byte[packet.Length - 31];
        try
        {
            using var gcm = new AesGcm(k.Message, 16);
            gcm.Decrypt(packet.Slice(3, 12), packet[15..^16], packet[^16..], text, Magic);
        }
        catch (AuthenticationTagMismatchException) { return null; }
        return Encoding.UTF8.GetString(text);
    }

    // ------------------------------------------------------------------------------------------ Bluetooth

    public static byte[] HashOf(string id) => SHA256.HashData(Encoding.UTF8.GetBytes(id))[..4];
    public static byte[] MacHash(string mac) => SHA256.HashData(Encoding.UTF8.GetBytes("bluehop-mac:" + mac.ToUpperInvariant()))[..3];
    /// <summary>Request numbers are 4 hex digits, so they fit.</summary>
    public static string NewRequestId() => RandomNumberGenerator.GetInt32(1, 0x10000).ToString("x4");

    static byte[] Number(long n) { var b = new byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)n); return b; }
    static byte[] TagAt(Keys k, long halfHour) => HMACSHA256.HashData(k.Tag, Number(halfHour))[..4];
    static byte[] SignAt(Keys k, ReadOnlySpan<byte> first20, long minute) => HMACSHA256.HashData(k.Sign, (byte[])[.. first20, .. Number(minute)])[..4];

    /// <summary>Phones and PCs may be this many minutes apart.</summary>
    const int MinutesApart = 2;

    /// <summary>The advertisement for a message, or null if it has no such form.</summary>
    public static byte[]? Beacon(Keys k, string selfId, ushort number, JsonObject m, DateTimeOffset at)
    {
        int kind = Array.IndexOf(Kinds, (string?)m["type"]);
        if (kind < 0) return null;
        var p = new byte[16];
        HashOf(selfId).CopyTo(p, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), number);
        p[6] = (byte)kind;
        if (kind == 0)
        {
            p[7] = (byte)(((bool?)m["playing"] == true ? 1 : 0) | ((bool?)m["call"] == true ? 2 : 0));
            if ((m["hs"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(h => (bool?)h["c"] == true) is { } c) MacHash((string?)c["h"] ?? "").CopyTo(p, 8);
        }
        else
        {
            if ((bool?)m["force"] == true) p[6] |= 0x10;
            if ((bool?)m["auto"] == true) p[6] |= 0x20;
            if ((bool?)m["call"] == true) p[6] |= 0x40;
            if ((bool?)m["connected"] == true) p[6] |= 0x80;
            if ((string?)m["to"] is { } to) HashOf(to).CopyTo(p, 7);
            if (ushort.TryParse((string?)m["id"], System.Globalization.NumberStyles.HexNumber, null, out var id)) BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(11), id);
            if ((string?)m["h"] is { Length: > 0 } h) MacHash(h).CopyTo(p, 13);
        }
        var b = new byte[BeaconSize];
        TagAt(k, at.ToUnixTimeSeconds() / 1800).CopyTo(b, 0);
        using var aes = Aes.Create();
        aes.Key = k.Block;
        aes.EncryptEcb(p, b.AsSpan(4, 16), PaddingMode.None);
        SignAt(k, b.AsSpan(0, 20), at.ToUnixTimeSeconds() / 60).CopyTo(b, 20);
        return b;
    }

    /// <summary>
    /// An advertisement back to a message. Null if it isn't from one of your devices, is this device's own, or comes from
    /// a device it hasn't met yet.
    /// </summary>
    /// <param name="idOf">The device with this hash (8 hex digits), if known.</param>
    /// <param name="macs">The headphones this device knows, to tell which one is meant.</param>
    public static JsonObject? ReadBeacon(Keys k, string selfId, byte[] b, Func<string, string?> idOf, IEnumerable<string> macs, DateTimeOffset at)
    {
        if (b.Length != BeaconSize) return null;
        long half = at.ToUnixTimeSeconds() / 1800, minute = at.ToUnixTimeSeconds() / 60;
        bool ours = false;
        for (long h = half - 1; h <= half + 1 && !ours; h++) ours = b.AsSpan(0, 4).SequenceEqual(TagAt(k, h));
        if (!ours) return null;
        bool signed = false;
        for (long n = minute - MinutesApart; n <= minute + MinutesApart; n++)
            signed |= CryptographicOperations.FixedTimeEquals(SignAt(k, b.AsSpan(0, 20), n), b.AsSpan(20, 4));
        if (!signed) return null;
        var p = new byte[16];
        using (var aes = Aes.Create())
        {
            aes.Key = k.Block;
            aes.DecryptEcb(b.AsSpan(4, 16), p, PaddingMode.None);
        }
        int kind = p[6] & 0x0F;
        if (kind >= Kinds.Length || p.AsSpan(0, 4).SequenceEqual(HashOf(selfId)) || idOf(Convert.ToHexString(p, 0, 4)) is not { } from) return null;
        string? Mac(int i) => p.AsSpan(i, 3).SequenceEqual(new byte[3]) ? null : macs.FirstOrDefault(m => MacHash(m).AsSpan().SequenceEqual(p.AsSpan(i, 3)));
        var m = new JsonObject
        {
            ["type"] = Kinds[kind], ["from"] = from, ["beacon"] = true,
            // Negative, so it's never taken for a Wi-Fi message with the same number
            ["seq"] = -1L - BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4)),
        };
        if (kind == 0)
        {
            m["playing"] = (p[7] & 1) != 0;
            m["call"] = (p[7] & 2) != 0;
            m["hc"] = Mac(8);
            return m;
        }
        if (!p.AsSpan(7, 4).SequenceEqual(new byte[4])) m["to"] = p.AsSpan(7, 4).SequenceEqual(HashOf(selfId)) ? selfId : "another";
        m["id"] = BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(11)).ToString("x4");
        m["h"] = Mac(13) ?? "";
        m["force"] = (p[6] & 0x10) != 0;
        m["auto"] = (p[6] & 0x20) != 0;
        m["call"] = (p[6] & 0x40) != 0;
        if ((p[6] & 0x80) != 0) m["connected"] = true;
        return m;
    }
}
