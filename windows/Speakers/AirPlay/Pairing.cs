namespace SoundBeam.Speakers.AirPlay;

/// <summary>Our long-term HomeKit identity (persisted), used for PIN pairing with Apple TVs and similar.</summary>
public sealed class PairingIdentity(string pairingId, byte[] seed)
{
    private byte[]? _public;
    public string PairingId { get; } = pairingId;
    public byte[] Seed { get; } = seed;
    public byte[] PublicKey => _public ??= Crypto.Ed25519Public(Seed);

    /// <summary>The last 12 hex digits as a MAC-style "AA:BB:..." device id.</summary>
    public string DeviceIdColon => string.Join(":", Enumerable.Range(0, 6).Select(i => PairingId[^12..].Substring(i * 2, 2)));

    public static PairingIdentity Create() =>
        new(Convert.ToHexString(Crypto.RandomBytes(8)), Crypto.RandomBytes(32));
}

/// <summary>What we remember about a receiver after a successful PIN pairing.</summary>
public sealed record PairedAccessory(string AccessoryId, byte[] PublicKey);

public sealed class PairingException(string message, bool needsPin = false) : IOException(message)
{
    public bool NeedsPin { get; } = needsPin;
}

/// <summary>
/// AirPlay 2 / HomeKit pairing over an <see cref="RtspConnection"/> (before encryption is enabled).
/// - <see cref="Transient"/>: SRP with the fixed PIN 3939, used by HomePod and most AirPlay 2 speakers.
/// - <see cref="PinSetup"/> + <see cref="Verify"/>: one-time PIN pairing followed by per-session verification.
/// </summary>
public static class Pairing
{
    private const string Ct = "application/octet-stream";

    private static Dictionary<int, byte[]> Post(RtspConnection rtsp, string path, byte[] body, string hkp)
    {
        RtspResponse r = rtsp.Request("POST", path, body, Ct, new Dictionary<string, string> { ["X-Apple-HKP"] = hkp });
        if (r.Status is 470 or 401) throw new PairingException("Receiver requires a PIN", needsPin: true);
        if (!r.Ok) throw new PairingException($"{path} failed (RTSP {r.Status})");
        Dictionary<int, byte[]> tlv = Tlv8.Decode(r.Body);
        if (tlv.TryGetValue(Tlv8.Error, out byte[]? err))
        {
            int code = err.Length > 0 ? err[0] : 0;
            throw new PairingException($"Pairing error {code}", needsPin: code is 2 or 3);
        }
        return tlv;
    }

    /// <summary>Returns the 64-byte shared secret.</summary>
    public static byte[] Transient(RtspConnection rtsp)
    {
        var m2 = Post(rtsp, "/pair-setup",
            Tlv8.Encode((Tlv8.Method, Tlv8.Byte(0)), (Tlv8.State, Tlv8.Byte(1)), (Tlv8.Flags, Tlv8.Byte(0x10))), "4");
        var srp = new SrpClient("Pair-Setup", "3939");
        byte[] salt = m2.GetValueOrDefault(Tlv8.Salt) ?? throw new PairingException("No salt in pair-setup M2");
        byte[] b = m2.GetValueOrDefault(Tlv8.PublicKey) ?? throw new PairingException("No public key in pair-setup M2");
        byte[] proof = srp.ProcessChallenge(salt, b);
        var m4 = Post(rtsp, "/pair-setup",
            Tlv8.Encode((Tlv8.State, Tlv8.Byte(3)), (Tlv8.PublicKey, Crypto.MinBytes(srp.PublicA)), (Tlv8.Proof, proof)), "4");
        byte[] serverProof = m4.GetValueOrDefault(Tlv8.Proof) ?? throw new PairingException("No proof in pair-setup M4");
        if (!srp.VerifyServer(serverProof)) throw new PairingException("Receiver proof did not verify");
        return srp.SessionKey;
    }

    /// <summary>Asks the receiver (e.g. Apple TV) to show a PIN on screen.</summary>
    public static void PinStart(RtspConnection rtsp)
    {
        RtspResponse r = rtsp.Request("POST", "/pair-pin-start", null, null, new Dictionary<string, string> { ["X-Apple-HKP"] = "3" });
        if (!r.Ok) throw new PairingException($"pair-pin-start failed (RTSP {r.Status})");
    }

    /// <summary>Full HomeKit pair-setup (M1..M6) with a user-entered PIN.</summary>
    public static PairedAccessory PinSetup(RtspConnection rtsp, string pin, PairingIdentity id)
    {
        var m2 = Post(rtsp, "/pair-setup", Tlv8.Encode((Tlv8.Method, Tlv8.Byte(0)), (Tlv8.State, Tlv8.Byte(1))), "3");
        var srp = new SrpClient("Pair-Setup", pin);
        byte[] proof = srp.ProcessChallenge(
            m2.GetValueOrDefault(Tlv8.Salt) ?? throw new PairingException("No salt"),
            m2.GetValueOrDefault(Tlv8.PublicKey) ?? throw new PairingException("No public key"));
        var m4 = Post(rtsp, "/pair-setup",
            Tlv8.Encode((Tlv8.State, Tlv8.Byte(3)), (Tlv8.PublicKey, Crypto.MinBytes(srp.PublicA)), (Tlv8.Proof, proof)), "3");
        if (!srp.VerifyServer(m4.GetValueOrDefault(Tlv8.Proof) ?? [])) throw new PairingException("Wrong PIN");

        byte[] k = srp.SessionKey;
        byte[] deviceX = Crypto.HkdfSha512(k, "Pair-Setup-Controller-Sign-Salt", "Pair-Setup-Controller-Sign-Info");
        byte[] idBytes = System.Text.Encoding.UTF8.GetBytes(id.PairingId);
        byte[] signature = Crypto.Ed25519Sign(id.Seed, [.. deviceX, .. idBytes, .. id.PublicKey]);
        byte[] sub = Tlv8.Encode((Tlv8.Identifier, idBytes), (Tlv8.Signature, signature), (Tlv8.PublicKey, id.PublicKey));
        byte[] encKey = Crypto.HkdfSha512(k, "Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");
        byte[] sealed_ = Crypto.ChaChaSeal(encKey, Crypto.LabelNonce("PS-Msg05"), sub);
        var m6 = Post(rtsp, "/pair-setup", Tlv8.Encode((Tlv8.State, Tlv8.Byte(5)), (Tlv8.EncryptedData, sealed_)), "3");
        byte[] enc = m6.GetValueOrDefault(Tlv8.EncryptedData) ?? throw new PairingException("No data in pair-setup M6");
        var acc = Tlv8.Decode(Crypto.ChaChaOpen(encKey, Crypto.LabelNonce("PS-Msg06"), enc));
        string accId = acc.TryGetValue(Tlv8.Identifier, out byte[]? a) ? System.Text.Encoding.UTF8.GetString(a) : throw new PairingException("No accessory id");
        byte[] accPk = acc.GetValueOrDefault(Tlv8.PublicKey) ?? throw new PairingException("No accessory key");
        return new PairedAccessory(accId, accPk);
    }

    /// <summary>HomeKit pair-verify (M1..M4). Returns the 32-byte shared secret.</summary>
    public static byte[] Verify(RtspConnection rtsp, PairingIdentity id, PairedAccessory? accessory)
    {
        var eph = Crypto.X25519KeyPairNew();
        var m2 = Post(rtsp, "/pair-verify", Tlv8.Encode((Tlv8.State, Tlv8.Byte(1)), (Tlv8.PublicKey, eph.Public)), "3");
        byte[] accEph = m2.GetValueOrDefault(Tlv8.PublicKey) ?? throw new PairingException("No public key in pair-verify M2");
        byte[] shared = Crypto.X25519Agree(eph.Secret, accEph);
        byte[] key = Crypto.HkdfSha512(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info");
        var sub = Tlv8.Decode(Crypto.ChaChaOpen(key, Crypto.LabelNonce("PV-Msg02"), m2.GetValueOrDefault(Tlv8.EncryptedData) ?? new byte[16]));
        if (accessory != null)
        {
            byte[] accId = sub.GetValueOrDefault(Tlv8.Identifier) ?? [];
            byte[] sig = sub.GetValueOrDefault(Tlv8.Signature) ?? [];
            if (!Crypto.Ed25519Verify(accessory.PublicKey, [.. accEph, .. accId, .. eph.Public], sig))
                throw new PairingException("Receiver identity changed - pair again", needsPin: true);
        }
        byte[] idBytes = System.Text.Encoding.UTF8.GetBytes(id.PairingId);
        byte[] signature = Crypto.Ed25519Sign(id.Seed, [.. eph.Public, .. idBytes, .. accEph]);
        byte[] sealed_ = Crypto.ChaChaSeal(key, Crypto.LabelNonce("PV-Msg03"),
            Tlv8.Encode((Tlv8.Identifier, idBytes), (Tlv8.Signature, signature)));
        Post(rtsp, "/pair-verify", Tlv8.Encode((Tlv8.State, Tlv8.Byte(3)), (Tlv8.EncryptedData, sealed_)), "3");
        return shared;
    }
}
