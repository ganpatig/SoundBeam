using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using static SoundBeam.Tests.PretendPc;

namespace SoundBeam.Tests;

/// <summary>The link over real sockets, and what strangers can do to it: nothing.</summary>
public class NetTests
{
    static (Net Net, Settings S, List<JsonObject> Got) Device(string id, string address, string code = "K7Q2-M9XP-4HDT")
    {
        var s = new Settings { Id = id, Name = id, Code = code };
        var n = new Net(s, Net.Port, IPAddress.Parse(address));
        var got = new List<JsonObject>();
        n.Received += (m, _) => { lock (got) got.Add(m); };
        return (n, s, got);
    }

    static int Count(List<JsonObject> l) { lock (l) return l.Count; }

    [Fact]
    public void StraightFromOneToTheOther()
    {
        // Devices that met before know each other's address
        var a = Device("a", "127.0.3.1");
        a.S.KnownPeers["b"] = new KnownPeer { Name = "b", Address = "127.0.3.2:47810" };
        a.Net.Dispose();
        a.Net = new Net(a.S, Net.Port, IPAddress.Parse("127.0.3.1"));
        a.Net.Received += (m, _) => { lock (a.Got) a.Got.Add(m); };
        var b = Device("b", "127.0.3.2");
        var other = Device("c", "127.0.3.3", "AAAA-BBBB-CCCC");
        a.Net.Send(new JsonObject { ["type"] = "hello", ["name"] = "a" }, "b");
        Until(() => Count(b.Got) == 1);
        Assert.Equal(("hello", "a"), ((string?)b.Got[0]["type"], (string?)b.Got[0]["from"]));
        b.Net.Send(new JsonObject { ["type"] = "hello" }, "a"); // it knows the way back now
        Until(() => Count(a.Got) == 1);
        Assert.Equal("127.0.3.2:47810", a.S.KnownPeers["b"].Address);
        Assert.Empty(other.Got);
        a.Net.Dispose(); b.Net.Dispose(); other.Net.Dispose();
    }

    /// <summary>What waited while this PC slept is old, and nothing else. A wrong clock is wrong by the same for as long as it's wrong.</summary>
    [Fact]
    public void AnOldMessageIsNoWrongClock()
    {
        var c = new Clocks();
        static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);
        Assert.True(c.Counts("a", S(0.08), 0));
        Assert.True(c.Counts("a", S(-115), 1)); // a little wrong doesn't matter
        // Three messages that waited through a night, all heard on waking up; then the usual ones
        foreach (double waited in new[] { 1560, 1500, 1498.5 }) Assert.False(c.Counts("a", S(waited), 10));
        Assert.Null(c.Off);
        Assert.True(c.Counts("a", S(0.04), 12));
        // Recorded, and sent again and again
        for (int i = 0; i <= 20; i++) Assert.False(c.Counts("a", S(200 + i * 4), 20 + i * 4));
        Assert.Null(c.Off);
        // A tablet that thinks it's an hour ago
        Assert.False(c.Counts("tablet", S(3600.1), 100));
        Assert.False(c.Counts("tablet", S(3600.18), 102));
        Assert.Null(c.Off);
        Assert.False(c.Counts("tablet", S(3600.09), 106));
        Assert.Equal(60, c.Off!.Value.TotalMinutes, 1);
        Assert.True(c.Counts("a", S(0.04), 107)); // the others are fine
        Assert.Equal(60, c.Off!.Value.TotalMinutes, 1);
        Assert.True(c.Counts("tablet", S(0.04), 110)); // its clock is set right
        Assert.Null(c.Off);
    }

    [Fact]
    public void StrangersAndRecordingsAreIgnored()
    {
        var b = Device("b", "127.0.3.12");
        var keys = new Proto.Keys(b.S.Code);
        using var u = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.3.11"), 0));
        var to = new IPEndPoint(IPAddress.Parse("127.0.3.12"), Net.Port);
        byte[] Packet(long seq, TimeSpan old, string code = "K7Q2-M9XP-4HDT", string? target = "b") => Proto.Seal(code == b.S.Code ? keys : new Proto.Keys(code), new JsonObject
        {
            ["type"] = "want", ["from"] = "a", ["to"] = target, ["seq"] = seq, ["ts"] = (DateTimeOffset.UtcNow - old).ToUnixTimeMilliseconds(),
        }.ToJsonString());
        void Send(byte[] p) => u.Send(p, p.Length, to);
        byte[] good = Packet(1, TimeSpan.Zero);
        Send(good);
        Until(() => Count(b.Got) == 1);
        Send(good);                                               // recorded and sent again
        using (var elsewhere = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.3.13"), 0)))
        {
            elsewhere.Send(good, good.Length, to);                // ... from another place
            Thread.Sleep(100);
            b.Net.Send(new JsonObject { ["type"] = "hello" }, "a");
            u.Client.ReceiveTimeout = 2_000;
            IPEndPoint? from = null;
            string answer = Proto.Open(keys, u.Receive(ref from))!; // the answer still goes to the device itself
            Assert.Equal("a", (string?)JsonNode.Parse(answer)!["to"]);
        }
        Send(Packet(2, TimeSpan.FromMinutes(3)));                 // an old one
        Send(Packet(3, TimeSpan.FromMinutes(-3)));                // one from the future
        Send(Packet(4, TimeSpan.Zero, "AAAA-BBBB-CCCC"));         // another code
        Send(Packet(5, TimeSpan.Zero, target: "c"));              // for someone else
        var changed = Packet(6, TimeSpan.Zero); changed[40] ^= 1; // changed on the way
        Send(changed);
        var r = new Random(1);
        for (int i = 0; i < 500; i++)                             // rubbish of every size
        {
            var x = new byte[r.Next(0, 1400)];
            r.NextBytes(x);
            if (i % 2 == 0 && x.Length > 3) "SB3"u8.CopyTo(x);
            Send(x);
        }
        foreach (string json in new[] { "[]", "null", "{}", "{\"from\":5}", "{\"from\":\"a\",\"ts\":\"x\"}", "{\"from\":{}}", "not json", "" }) Send(Proto.Seal(keys, json));
        byte[] last = Packet(7, TimeSpan.Zero);
        Until(() => { Send(last); return Count(b.Got) == 2; });   // and it still listens (a busy PC loses a few of so many at once; the same one again never counts twice)
        Thread.Sleep(200);
        Assert.Equal(2, Count(b.Got));
        b.Net.Dispose();
    }

    /// <summary>Another pair code is another family: the old one's last message is dealt with before the change, never after it.</summary>
    [Fact]
    public async Task NothingFromTheOldFamilyComesAfterANewCode()
    {
        var b = Device("b", "127.0.3.32");
        using var u = new UdpClient(new IPEndPoint(IPAddress.Parse("127.0.3.31"), 0));
        void Say(Proto.Keys k, int seq)
        {
            byte[] p = Proto.Seal(k, new JsonObject { ["type"] = "hello", ["from"] = "a", ["seq"] = seq, ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }.ToJsonString());
            u.Send(p, p.Length, new IPEndPoint(IPAddress.Parse("127.0.3.32"), Net.Port));
        }
        using ManualResetEventSlim busy = new(), go = new();
        b.Net.Received += (_, _) => { busy.Set(); go.Wait(10_000); };
        var old = new Proto.Keys(b.S.Code);
        Say(old, 1);
        Assert.True(busy.Wait(5_000));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        b.S.Code = "AAAA-BBBB-CCCC";
        var now = new Proto.Keys(b.S.Code);
        var enough = clock.Elapsed * 2 + TimeSpan.FromMilliseconds(400);
        var change = Task.Run(b.Net.CodeChanged);
        Assert.NotSame(change, await Task.WhenAny(change, Task.Delay(enough))); // it waits for the message that's being dealt with
        go.Set();
        await change.WaitAsync(TimeSpan.FromSeconds(5));
        int[] Heard() { lock (b.Got) return b.Got.Select(m => (int)m["seq"]!).ToArray(); }
        Say(old, 2);
        Say(now, 3);
        Until(() => Heard().Contains(3));
        Assert.Equal([1, 3], Heard()); // the new family is heard, the old one isn't
        b.Net.Dispose();
    }

    [Fact]
    public void StrangeMessagesFromYourOwnDevicesBreakNothing()
    {
        // An older or newer SoundBeam with the same code may say things in another form
        var air = new Air();
        var pc = new PretendDevice(air, "PC", new PretendBuds("A1B2C3D4E5F6", "Buds"));
        var odd = air.Join(new Settings { Id = "odd", Name = "Odd", Code = pc.Settings.Code });
        foreach (string json in new[]
        {
            """{"type":"hello"}""", """{"type":"hello","name":5,"hs":"x","sp":7}""", """{"type":"hello","name":null,"hs":[1,{"h":5},{"h":"zz"}],"sp":[{},{"i":5},{"i":[1,2]}]}""",
            """{"type":"want"}""", """{"type":"want","h":5,"id":[]}""", """{"type":"ok"}""", """{"type":"spvol","i":["x"],"v":"loud"}""", """{"type":"spwant"}""", """{"type":7}""", """{"type":"new thing"}""", "{}",
        }) odd.Tell(JsonNode.Parse(json)!.AsObject());
        Thread.Sleep(300);
        odd.Tell(JsonNode.Parse("""{"type":"hello","name":"Phone","plat":"android"}""")!.AsObject());
        Until(() => pc.Knows("Phone"));
        pc.Dispose();
    }
}
