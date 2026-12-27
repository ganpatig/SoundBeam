using System.Text.Json.Nodes;

namespace SoundBeam.Tests;

/// <summary>The link between your devices: the same bytes as on Android (ProtoTest.kt has the same values).</summary>
public class PairingTests
{
    static readonly Proto.Keys K = new("abcd-2345");
    static readonly DateTimeOffset At = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    [Fact]
    public void MessagesAreEncryptedAndCantBeChanged()
    {
        const string json = "{\"type\":\"hello\",\"name\":\"Büro\"}";
        byte[] p = Proto.Seal(K, json, new byte[12]);
        Assert.True(PacketVector == Convert.ToHexString(p), Convert.ToHexString(p));
        Assert.DoesNotContain("hello", System.Text.Encoding.Latin1.GetString(p));
        Assert.Equal(json, Proto.Open(new Proto.Keys("ABCD 2345"), p));
        Assert.Null(Proto.Open(new Proto.Keys("ABCD-2346"), p));
        for (int i = 0; i < p.Length; i++)
        {
            var bad = p.ToArray();
            bad[i] ^= 1;
            Assert.Null(Proto.Open(K, bad));
        }
        Assert.Null(Proto.Open(K, []));
        Assert.Null(Proto.Open(K, p.AsSpan(0, 20)));
        Assert.NotEqual(Proto.Seal(K, json), Proto.Seal(K, json)); // never the same twice
    }

    const string PacketVector = "534233000000000000000000000000BD6D60FD6DB9266BAE7D55BAF75A9CC8D432D83B1606AFA20C70421CDC697EAB37C80D10BD43E53D9E4D8F6251DB14";

    static readonly JsonObject Want = new() { ["type"] = "want", ["to"] = "phone1", ["id"] = "beef", ["h"] = "02AB5C445566", ["auto"] = true };

    static JsonObject? Read(byte[] b, DateTimeOffset at, string self = "phone1") =>
        Proto.ReadBeacon(K, self, b, h => h == Convert.ToHexString(Proto.HashOf("pc1")) ? "pc1" : null, ["02AB5C445566"], at);

    const string BeaconVector = "2EF476C302CCBD31E47235702D4824E8AD48CCC937F5AB9F";

    [Fact]
    public void ABluetoothMessageSaysWhatItShould()
    {
        byte[] b = Proto.Beacon(K, "pc1", 0x1234, Want, At)!;
        Assert.True(BeaconVector == Convert.ToHexString(b), Convert.ToHexString(b));
        var m = Read(b, At)!;
        Assert.Equal(("want", "pc1", "phone1", "beef", "02AB5C445566"), ((string?)m["type"], (string?)m["from"], (string?)m["to"], (string?)m["id"], (string?)m["h"]));
        Assert.True((bool?)m["auto"]);
        Assert.Null(m["connected"]);
        Assert.Equal("another", (string?)Read(b, At, "tablet")!["to"]);
        Assert.Null(Read(b, At, "pc1")); // its own
    }

    [Fact]
    public void ARecordedOneIsWorthNothingLater()
    {
        byte[] b = Proto.Beacon(K, "pc1", 1, Want, At)!;
        for (int d = -2; d <= 2; d++) Assert.NotNull(Read(b, At.AddMinutes(d)));
        Assert.Null(Read(b, At.AddMinutes(3)));
        Assert.Null(Read(b, At.AddMinutes(-3)));
    }

    [Fact]
    public void NobodyCanFollowADeviceByItsBluetooth()
    {
        // No byte of two messages an hour apart is the same by more than chance: no fixed name, tag or number in them
        byte[] a = Proto.Beacon(K, "pc1", 1, Want, At)!, b = Proto.Beacon(K, "pc1", 2, Want, At.AddHours(1))!;
        Assert.NotEqual(a[..4], b[..4]);
        Assert.InRange(a.Zip(b).Count(x => x.First == x.Second), 0, 3);
    }

    [Fact]
    public void NewCodesAreHardToGuess()
    {
        var codes = Enumerable.Range(0, 20).Select(_ => Settings.NewCode()).ToHashSet();
        Assert.Equal(20, codes.Count);
        Assert.All(codes, c => Assert.Equal(12, Proto.NormalizeCode(c).Length));
    }
}
