using System.Numerics;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Math.EC.Rfc7748;

namespace SoundBeam.Speakers.AirPlay;

public static class Crypto
{
    public static byte[] RandomBytes(int n) => RandomNumberGenerator.GetBytes(n);

    public static byte[] Sha512(params byte[][] parts)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        foreach (byte[] p in parts) h.AppendData(p);
        return h.GetHashAndReset();
    }

    public static byte[] HkdfSha512(byte[] ikm, string salt, string info, int len = 32) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA512, ikm, len, System.Text.Encoding.ASCII.GetBytes(salt), System.Text.Encoding.ASCII.GetBytes(info));

    /// <summary>12-byte nonce: 4 zero bytes followed by an 8-byte label such as "PS-Msg05".</summary>
    public static byte[] LabelNonce(string label)
    {
        var n = new byte[12];
        byte[] l = System.Text.Encoding.ASCII.GetBytes(label);
        Array.Copy(l, 0, n, 12 - l.Length, l.Length);
        return n;
    }

    /// <summary>12-byte nonce with a little-endian 64-bit counter in bytes 4..11.</summary>
    public static byte[] CounterNonce(long counter)
    {
        var n = new byte[12];
        for (int i = 0; i < 8; i++) n[4 + i] = (byte)((ulong)counter >> (8 * i));
        return n;
    }

    /// <summary>Returns ciphertext with the 16-byte tag appended (one-off messages; see <see cref="ChaChaKey"/>).</summary>
    public static byte[] ChaChaSeal(byte[] key, byte[] nonce, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad = default)
    {
        using var k = new ChaChaKey(key);
        return k.Seal(nonce, plain, aad);
    }

    /// <summary>Input is ciphertext with the 16-byte tag appended. Throws on authentication failure.</summary>
    public static byte[] ChaChaOpen(byte[] key, byte[] nonce, ReadOnlySpan<byte> sealed_, ReadOnlySpan<byte> aad = default)
    {
        using var k = new ChaChaKey(key);
        return k.Open(nonce, sealed_, aad);
    }

    // --- Ed25519 (long-term identity) -------------------------------------------------------

    public static byte[] Ed25519Public(byte[] seed) => new Ed25519PrivateKeyParameters(seed, 0).GeneratePublicKey().GetEncoded();

    public static byte[] Ed25519Sign(byte[] seed, byte[] msg)
    {
        var s = new Ed25519Signer();
        s.Init(true, new Ed25519PrivateKeyParameters(seed, 0));
        s.BlockUpdate(msg, 0, msg.Length);
        return s.GenerateSignature();
    }

    public static bool Ed25519Verify(byte[] pub, byte[] msg, byte[] sig)
    {
        try
        {
            var s = new Ed25519Signer();
            s.Init(false, new Ed25519PublicKeyParameters(pub, 0));
            s.BlockUpdate(msg, 0, msg.Length);
            return s.VerifySignature(sig);
        }
        catch
        {
            return false;
        }
    }

    // --- X25519 (ephemeral key agreement) ---------------------------------------------------

    public sealed record X25519KeyPair(byte[] Secret, byte[] Public);

    public static X25519KeyPair X25519KeyPairNew()
    {
        var sk = new byte[X25519.ScalarSize];
        X25519.GeneratePrivateKey(new Org.BouncyCastle.Security.SecureRandom(), sk);
        var pk = new byte[X25519.PointSize];
        X25519.GeneratePublicKey(sk, 0, pk, 0);
        return new X25519KeyPair(sk, pk);
    }

    public static byte[] X25519Agree(byte[] secret, byte[] peerPublic)
    {
        var out_ = new byte[X25519.PointSize];
        X25519.ScalarMult(secret, 0, peerPublic, 0, out_, 0);
        return out_;
    }

    // --- helpers ----------------------------------------------------------------------------

    /// <summary>Big-endian magnitude without a sign byte.</summary>
    public static byte[] MinBytes(BigInteger v)
    {
        byte[] b = v.ToByteArray(isUnsigned: true, isBigEndian: true);
        return b.Length == 0 ? [0] : b;
    }

    public static byte[] Padded(BigInteger v, int len)
    {
        byte[] b = MinBytes(v);
        if (b.Length >= len) return b;
        var r = new byte[len];
        Array.Copy(b, 0, r, len - b.Length, b.Length);
        return r;
    }

    public static BigInteger FromBytes(byte[] b) => new(b, isUnsigned: true, isBigEndian: true);

    public static string ToHex(byte[] b) => Convert.ToHexStringLower(b);

    public static byte[] FromHex(string hex) => Convert.FromHexString(hex);
}

/// <summary>
/// A ChaCha20-Poly1305 key kept ready for many messages (audio packets, control frames), so the cipher isn't set up
/// again for each one. Uses Windows' own cipher where it has one (Windows 11, Windows 10 from build 20142) and
/// BouncyCastle's on older Windows 10. Not thread-safe: callers on several threads lock around it.
/// </summary>
public sealed class ChaChaKey : IDisposable
{
    private readonly byte[] _key;
    private readonly ChaCha20Poly1305? _os;

    public ChaChaKey(byte[] key) : this(key, ChaCha20Poly1305.IsSupported) { }

    /// <summary><paramref name="useWindows"/> false: BouncyCastle only, as on older Windows 10 (tests compare the two).</summary>
    internal ChaChaKey(byte[] key, bool useWindows)
    {
        _key = key;
        _os = useWindows ? new ChaCha20Poly1305(key) : null;
    }

    /// <summary>Seals into <paramref name="dest"/>: ciphertext then the 16-byte tag (plain.Length + 16 bytes).</summary>
    public void Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, Span<byte> dest, ReadOnlySpan<byte> aad = default)
    {
        if (_os != null)
        {
            _os.Encrypt(nonce, plain, dest[..plain.Length], dest.Slice(plain.Length, 16), aad);
            return;
        }
        // A fresh BouncyCastle cipher each time: it refuses a nonce twice, and an AirPlay retransmit re-seals a packet.
        var c = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
        c.Init(true, new AeadParameters(new KeyParameter(_key), 128, nonce.ToArray(), aad.ToArray()));
        int n = c.ProcessBytes(plain, dest);
        c.DoFinal(dest[n..]);
    }

    public byte[] Seal(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> plain, ReadOnlySpan<byte> aad = default)
    {
        var out_ = new byte[plain.Length + 16];
        Seal(nonce, plain, out_, aad);
        return out_;
    }

    /// <summary>Input is ciphertext with the 16-byte tag appended. Throws on authentication failure.</summary>
    public byte[] Open(ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> sealed_, ReadOnlySpan<byte> aad = default)
    {
        if (sealed_.Length < 16) throw new CryptographicException("Sealed data too short");
        var out_ = new byte[sealed_.Length - 16];
        if (_os != null)
        {
            _os.Decrypt(nonce, sealed_[..^16], sealed_[^16..], out_, aad);
            return out_;
        }
        var c = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
        c.Init(false, new AeadParameters(new KeyParameter(_key), 128, nonce.ToArray(), aad.ToArray()));
        try
        {
            int n = c.ProcessBytes(sealed_, out_);
            c.DoFinal(out_.AsSpan(n));
        }
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException e) { throw new CryptographicException(e.Message); }
        return out_;
    }

    public void Dispose() => _os?.Dispose();
}
