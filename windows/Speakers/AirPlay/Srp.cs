using System.Numerics;
using System.Text;

namespace SoundBeam.Speakers.AirPlay;

/// <summary>
/// SRP-6a client as used by HomeKit / AirPlay 2 pair-setup: 3072-bit group from RFC 5054, SHA-512,
/// username "Pair-Setup". Follows csrp semantics (what AirPlay receivers implement): k and u hash
/// the values padded to the modulus length, while H(N) xor H(g) in the proof uses them unpadded.
/// </summary>
public sealed class SrpClient
{
    private const int NLen = 384;

    private static readonly BigInteger N = BigInteger.Parse(
        "0FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B" +
        "139B22514A08798E3404DDEF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485" +
        "B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7EDEE386BFB5A899FA5AE9F24117C4B1F" +
        "E649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F83655D23" +
        "DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32" +
        "905E462E36CE3BE39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF69558" +
        "17183995497CEA956AE515D2261898FA051015728E5A8AAAC42DAD33170D04507A33A85521" +
        "ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7ABF5AE8CDB0933D7" +
        "1E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B1817" +
        "7B200CBBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82" +
        "D120A93AD2CAFFFFFFFFFFFFFFFF",
        System.Globalization.NumberStyles.HexNumber);

    private static readonly BigInteger G = 5;

    private readonly string _username;
    private readonly string _password;
    private readonly BigInteger _a;
    private byte[]? _m1;

    /// <param name="privateKey">Random by default; injectable for tests.</param>
    public SrpClient(string username, string password, byte[]? privateKey = null)
    {
        _username = username;
        _password = password;
        _a = Crypto.FromBytes(privateKey ?? Crypto.RandomBytes(32));
        PublicA = BigInteger.ModPow(G, _a, N);
    }

    public BigInteger PublicA { get; }

    public byte[] SessionKey { get; private set; } = [];

    /// <summary>Processes the server salt and public value B, returning the client proof M1.</summary>
    public byte[] ProcessChallenge(byte[] salt, byte[] bBytes)
    {
        BigInteger b = Crypto.FromBytes(bBytes);
        if (b % N == 0) throw new ArgumentException("Invalid SRP server value");
        BigInteger k = Crypto.FromBytes(Crypto.Sha512(Crypto.Padded(N, NLen), Crypto.Padded(G, NLen)));
        BigInteger u = Crypto.FromBytes(Crypto.Sha512(Crypto.Padded(PublicA, NLen), Crypto.Padded(b, NLen)));
        if (u.IsZero) throw new ArgumentException("Invalid SRP scrambler");
        byte[] inner = Crypto.Sha512(Encoding.UTF8.GetBytes($"{_username}:{_password}"));
        BigInteger x = Crypto.FromBytes(Crypto.Sha512(Crypto.MinBytes(Crypto.FromBytes(salt)), inner));
        BigInteger v = BigInteger.ModPow(G, x, N);
        BigInteger @base = ((b - k * v) % N + N) % N;
        BigInteger s = BigInteger.ModPow(@base, _a + u * x, N);
        SessionKey = Crypto.Sha512(Crypto.MinBytes(s));

        byte[] hN = Crypto.Sha512(Crypto.MinBytes(N));
        byte[] hG = Crypto.Sha512(Crypto.MinBytes(G));
        var hXor = new byte[hN.Length];
        for (int i = 0; i < hN.Length; i++) hXor[i] = (byte)(hN[i] ^ hG[i]);
        byte[] hI = Crypto.Sha512(Encoding.UTF8.GetBytes(_username));
        _m1 = Crypto.Sha512(hXor, hI, Crypto.MinBytes(Crypto.FromBytes(salt)), Crypto.MinBytes(PublicA), Crypto.MinBytes(b), SessionKey);
        return _m1;
    }

    public bool VerifyServer(byte[] m2)
    {
        if (_m1 == null) return false;
        byte[] expected = Crypto.Sha512(Crypto.MinBytes(PublicA), _m1, SessionKey);
        return expected.AsSpan().SequenceEqual(m2);
    }
}
