using SoundBeam.Speakers;
using static SoundBeam.Tests.PretendPc;

namespace SoundBeam.Tests;

/// <summary>Headphones between a phone and a PC that share a Wi-Fi.</summary>
public class HeadphonesFollowTests
{
    internal const string Buds = "A1B2C3D4E5F6";

    internal static (Air, PretendBuds, PretendDevice Phone, PretendDevice Pc) Home(string? pcWifi = "home")
    {
        var air = new Air();
        var buds = new PretendBuds(Buds, "Buds");
        var phone = new PretendDevice(air, "Phone", buds);
        var pc = new PretendDevice(air, "PC", buds);
        buds.On = phone;
        phone.Hub.HeadphonesChanged();
        Until(() => phone.Knows("PC") && pc.Knows("Phone") && pc.Hub.OwnerOf(Buds)?.Name == "Phone");
        if (pcWifi != "home")
        {
            Thread.Sleep(700); // what they still had to say has arrived; Windows and Android tell of a new network about a second late
            pc.Radio.Move(pcWifi);
            phone.Radio.Move("home");
            Until(() => !phone.Knows("PC") && !pc.Knows("Phone"));
        }
        return (air, buds, phone, pc);
    }

    static double Took(Action what, Func<bool> until)
    {
        double at = LoopNow;
        what();
        Until(until);
        return LoopNow - at;
    }
    static double LoopNow => Environment.TickCount64 / 1000.0;

    [Fact]
    public void PressPlayAndTheyCome()
    {
        var (_, buds, phone, pc) = Home();
        phone.Play();
        double took = Took(() => pc.Play(), () => buds.On == pc);
        Assert.InRange(took, 0, 1);
        Assert.False(phone.Playing);
        Assert.False(phone.PlayedOutLoud); // it paused before it let go
        Assert.True(pc.Playing);
        Until(() => phone.Hub.OwnerOf(Buds)?.Name == "PC");
        Until(() => pc.LastNews == "Buds: Now on this PC" && phone.LastNews.Contains("Now on PC"));
        // and back, by pressing play on the phone
        took = Took(() => phone.Play(), () => buds.On == phone);
        Assert.InRange(took, 0, 1);
        Assert.False(pc.Playing);
        Assert.False(pc.PlayedOutLoud);
        Thread.Sleep(600);
        Assert.Same(phone, buds.On);
        Assert.Equal(2, buds.Connects);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ACallKeepsThemUnlessYouInsist()
    {
        var (_, buds, phone, pc) = Home();
        phone.Hub.SetCall(true);
        pc.Play();
        Until(() => pc.LastNews.StartsWith("Phone is on a call"));
        Thread.Sleep(300);
        Assert.Same(phone, buds.On);
        lock (pc.News) pc.News[^1].Click!();
        Until(() => buds.On == pc);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ACallTakesThem()
    {
        var (_, buds, phone, pc) = Home();
        Until(() => pc.Hub.Moving == null); pc.Take(Buds, true);
        pc.Play();
        phone.Hub.SetCall(true);
        Until(() => buds.On == phone);
        Assert.False(pc.Playing);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void LostMessagesOnlyCostAMoment()
    {
        var (air, buds, phone, pc) = Home();
        air.Loses = (type, n) => n % 2 == 0; // every other message of each kind
        double took = Took(() => pc.Play(), () => buds.On == pc);
        Assert.InRange(took, 0, 3);
        Until(() => phone.Hub.OwnerOf(Buds)?.Name == "PC");
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ADeviceThatDoesntAnswerIsNotWaitedForLong()
    {
        var (_, buds, phone, pc) = Home();
        phone.Radio.Asleep = true;
        buds.On = null; // switched off, or out of reach
        double took = Took(() => pc.Play(), () => buds.On == pc);
        Assert.InRange(took, 0, 2.5);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void WhatWasPausedDoesntTakeThemStraightBack()
    {
        var (_, buds, phone, pc) = Home();
        phone.Play();
        pc.Play();
        Until(() => buds.On == pc);
        phone.Play(pressed: false); // some apps start again by themselves when the sound changes places
        Thread.Sleep(800);
        Assert.Same(pc, buds.On);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void BothPressPlayAtOnce()
    {
        var (_, buds, phone, pc) = Home();
        Parallel.Invoke(() => pc.Play(), () => phone.Play());
        Thread.Sleep(2500);
        var on = buds.On;
        Assert.NotNull(on);
        int connects = buds.Connects;
        Thread.Sleep(1500);
        Assert.Same(on, buds.On); // no tug of war
        Assert.Equal(connects, buds.Connects);
        phone.Dispose(); pc.Dispose();
    }
}

/// <summary>When headphones stay where they are, and what happens by hand.</summary>
public class HeadphonesStayTests
{
    const string Buds = HeadphonesFollowTests.Buds;

    [Fact]
    public void OffMeansOff()
    {
        var (_, buds, phone, pc) = HeadphonesFollowTests.Home();
        pc.Settings.Auto = false;
        pc.Play();
        Thread.Sleep(700);
        Assert.Same(phone, buds.On);
        Until(() => pc.Hub.Moving == null); pc.Take(Buds, true); // by hand it still works
        Assert.Same(pc, buds.On);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void SoundOnSpeakersIsNoReasonToMove()
    {
        var (_, buds, phone, pc) = HeadphonesFollowTests.Home();
        pc.OnSpeakers = true;
        pc.Play();
        Thread.Sleep(700);
        Assert.Same(phone, buds.On);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ALoudspeakerNeverFollows()
    {
        var air = new Air();
        var speaker = new PretendBuds("A1B2C3D4E5A7", "Speaker", worn: false);
        var phone = new PretendDevice(air, "Phone", speaker);
        var pc = new PretendDevice(air, "PC", speaker);
        speaker.On = phone;
        phone.Hub.HeadphonesChanged();
        Until(() => pc.Hub.OwnerOf(speaker.Mac)?.Name == "Phone");
        pc.Play();
        Thread.Sleep(600);
        Assert.Same(phone, speaker.On);
        Until(() => pc.Hub.Moving == null); pc.Take(speaker.Mac, true); // choosing it in the list moves it
        Assert.Same(pc, speaker.On);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void InTheirCaseNobodyIsBothered()
    {
        var air = new Air();
        var buds = new PretendBuds(Buds, "Buds") { InCase = true };
        var pc = new PretendDevice(air, "PC", buds);
        Until(() => pc.Hub.Headsets.Count == 1);
        pc.Play();
        Thread.Sleep(1500);
        Assert.Empty(pc.News);
        Assert.Null(pc.Hub.Moving);
        // Out of the case while it plays: they say so, and connect
        Assert.Contains(Buds, pc.Radio.Watched);
        buds.InCase = false;
        pc.Radio.HeadsetWakes(Buds);
        Until(() => buds.On == pc);
        pc.Dispose();
    }

    [Fact]
    public void AFailureSaysWhatToDo()
    {
        var air = new Air();
        var buds = new PretendBuds(Buds, "Buds") { InCase = true };
        var pc = new PretendDevice(air, "PC", buds);
        Until(() => pc.Hub.Headsets.Count == 1);
        pc.Take(Buds, false);
        Assert.Equal("Couldn't connect Buds: Take them out of their case, then click to try again.", pc.LastNews);
        pc.Dispose();
    }

    [Fact]
    public void NothingIsSentWhileNothingHappens()
    {
        var (air, _, phone, pc) = HeadphonesFollowTests.Home();
        Thread.Sleep(2600);
        int before = air.Messages;
        Thread.Sleep(4000);
        Assert.Equal(before, air.Messages);
        Assert.False(phone.Radio.Listening || pc.Radio.Listening); // on the same Wi-Fi Bluetooth isn't needed
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ADeviceThatLeavesIsNoticed()
    {
        var (_, _, phone, pc) = HeadphonesFollowTests.Home();
        phone.Dispose();
        Until(() => !pc.Knows("Phone"), 1);
        Assert.Contains(pc.Hub.Peers, p => p is { Name: "Phone", Here: false }); // still one of your devices
        pc.Hub.Forget("id-Phone");
        Assert.Empty(pc.Hub.Peers);
        pc.Dispose();
    }

    [Fact]
    public void AnotherCodeHearsNothing()
    {
        var air = new Air();
        var pc = new PretendDevice(air, "PC");
        var stranger = new Settings { Name = "Stranger", Id = "id-stranger", Code = "AAAA-BBBB-CCCC" };
        using var hub = new Hub(stranger, air.Join(stranger), pc);
        hub.Ask();
        Thread.Sleep(500);
        Assert.Empty(pc.Hub.Peers);
        Assert.Empty(hub.Peers);
        pc.Dispose();
    }
}

/// <summary>Headphones between devices that don't share a Wi-Fi: over Bluetooth.</summary>
public class HeadphonesNearbyTests
{
    const string Buds = HeadphonesFollowTests.Buds;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheyComeOverBluetoothToo(bool lossy)
    {
        var (air, buds, phone, pc) = HeadphonesFollowTests.Home(pcWifi: null);
        Until(() => phone.Radio.Listening); // it has headphones that the other, somewhere else, may want
        Assert.False(pc.Radio.Listening);   // and this one has nothing to give
        if (lossy) air.Loses = (type, n) => n % 2 == 0;
        phone.Play();
        pc.Play();
        Until(() => buds.On == pc, 12);
        Assert.False(phone.Playing);
        Assert.False(phone.PlayedOutLoud);
        Assert.True(air.Beacons > 0);
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ThePhoneLeftTheWifiWithoutAWord()
    {
        var (_, buds, phone, pc) = HeadphonesFollowTests.Home();
        phone.Radio.Move("cellular"); // it notices, the PC can't
        Until(() => phone.Radio.Listening);
        Assert.True(pc.Knows("Phone"));
        phone.Play();
        pc.Play();
        Until(() => buds.On == pc, 12);
        Assert.False(phone.PlayedOutLoud);
        Assert.False(pc.Knows("Phone"));
        phone.Dispose(); pc.Dispose();
    }

    [Fact]
    public void ACallKeepsThemThereToo()
    {
        var (_, buds, phone, pc) = HeadphonesFollowTests.Home(pcWifi: "office");
        Until(() => phone.Radio.Listening);
        phone.Hub.SetCall(true);
        pc.Play();
        Until(() => pc.LastNews.StartsWith("Phone is on a call"), 10);
        Assert.Same(phone, buds.On);
        phone.Dispose(); pc.Dispose();
    }
}

/// <summary>Network speakers between two devices.</summary>
public class SpeakersBetweenDevicesTests
{
    sealed class NoBuds : IHeadphones
    {
        public List<Headset> List() => [];
        public Task<bool> Connect(string mac, bool deep) => Task.FromResult(false);
        public Task<bool> Disconnect(string mac) => Task.FromResult(false);
        public Task PauseMusic() => Task.CompletedTask;
    }

    static (PretendPc A, Hub HubA, PretendPc B, Hub HubB) Two()
    {
        var air = new Air();
        var a = new PretendPc("Kitchen", "Living room");
        var b = new PretendPc(a);
        Hub Join(PretendPc pc, string name)
        {
            pc.Settings.Name = name;
            pc.Settings.Id = "id-" + name;
            pc.Settings.Code = "K7Q2-M9XP-4HDT";
            var h = new Hub(pc.Settings, air.Join(pc.Settings), new NoBuds());
            h.Attach(pc.Engine);
            return h;
        }
        var (ha, hb) = (Join(a, "Desk"), Join(b, "Phone"));
        Until(() => ha.Peers.Any(p => p.Here) && hb.Peers.Any(p => p.Here));
        return (a, ha, b, hb);
    }

    [Fact]
    public void EachSeesAndControlsWhatTheOtherPlays()
    {
        var (a, ha, b, hb) = Two();
        a.PlayOn(0);
        Until(() => b.View(0).PeerName == "Desk");
        Assert.False(b.View(0).On);
        Assert.Null(b.View(1).PeerName);
        // its volume, from the other device
        Until(() => b.View(0).Volume == a.View(0).Volume);
        for (int v = 20; v <= 64; v += 4)
        {
            b.Engine.SetVolume(b.Id(0), v);
            Assert.Equal(v, b.View(0).Volume); // the slider stays under the finger
            Thread.Sleep(20);
        }
        Until(() => a.Speakers[0].Volume == 64 && a.View(0).Volume == 64);
        Thread.Sleep(1200);
        Assert.Equal((64, 64, 64), (a.Speakers[0].Volume, a.View(0).Volume, b.View(0).Volume));
        // the keys of the one that plays show on the other too, while its list is open
        hb.Watch(true);
        Thread.Sleep(200);
        a.Engine.PressVolume(1);
        Until(() => b.View(0).Volume == 66);
        ha.Dispose(); hb.Dispose(); b.Dispose(); a.Dispose();
    }

    [Fact]
    public void PlayingThereMovesItHere()
    {
        var (a, ha, b, hb) = Two();
        a.PlayOn(0);
        Until(() => b.View(0).PeerName == "Desk");
        b.PlayOn(0);
        Until(() => !a.Engine.Playing);
        Assert.False(a.View(0).On);
        Assert.Contains("Phone", a.Engine.Notice);
        Until(() => a.View(0).PeerName == "Phone" && b.View(0).PeerName == null);
        Assert.Equal((2, 0), (a.Speakers[0].Sessions, a.Speakers[0].Overlaps)); // one after the other, never both at once
        // and back
        a.PlayOn(0);
        Until(() => !b.Engine.Playing && b.View(0).PeerName == "Desk");
        ha.Dispose(); hb.Dispose(); b.Dispose(); a.Dispose();
    }

    [Fact]
    public void OneOfTwoSpeakersMoves()
    {
        var (a, ha, b, hb) = Two();
        a.PlayOn(0);
        a.Engine.Add(a.Id(1));
        Until(() => a.View(1).State == SpeakerState.Playing && b.View(1).PeerName == "Desk");
        b.PlayOn(1);
        Until(() => !a.View(1).On);
        Assert.True(a.View(0).On); // the other goes on
        Assert.True(a.Engine.Playing);
        ha.Dispose(); hb.Dispose(); b.Dispose(); a.Dispose();
    }
}
