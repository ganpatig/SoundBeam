using Rule = SoundBeam.Firewall.Rule;

namespace SoundBeam.Tests;

/// <summary>Whether Windows Firewall lets your devices in, with the rules it really makes.</summary>
public class FirewallTests
{
    const int Private = 2, Public = 4, Everywhere = int.MaxValue, Tcp = 6, Udp = 17, Any = 256;

    static readonly Rule Own = new(true, Everywhere, Any, null);
    /// <summary>Windows' own question makes two rules for each kind of network: allowed, or closed without an answer.</summary>
    static Rule[] Asked(bool yes, int network) => [new(yes, network, Tcp, "*"), new(yes, network, Udp, "*")];

    [Fact]
    public void NoRuleLetsNobodyIn() => Assert.False(Firewall.LetsIn(Private, []));

    [Fact]
    public void SoundBeamsOwnRule()
    {
        Assert.True(Firewall.LetsIn(Private, [Own]));
        Assert.True(Firewall.LetsIn(Public, [Own]));
        Assert.False(Firewall.LetsIn(Private, [new(true, Everywhere, Udp, "47810")])); // before 0.8: no speaker could fetch its stream
    }

    [Fact]
    public void WindowsOwnQuestion()
    {
        Assert.True(Firewall.LetsIn(Private, Asked(true, Private)));
        Assert.False(Firewall.LetsIn(Public, Asked(true, Private))); // this Wi-Fi is another kind
        Assert.False(Firewall.LetsIn(Private, Asked(false, Private)));
        Assert.False(Firewall.LetsIn(Private, [Own, .. Asked(false, Private)])); // blocking wins
        Assert.True(Firewall.LetsIn(Private, [Own, .. Asked(false, Public)]));
    }

    [Fact]
    public void ItCanBeReadOnThisPc()
    {
        var t = System.Diagnostics.Stopwatch.StartNew();
        Firewall.LetsIn(); // for the test program: whatever it says, it doesn't fail or take long
        Assert.InRange(t.ElapsedMilliseconds, 0, 5000);
    }
}
