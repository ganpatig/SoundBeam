using SoundBeam.Speakers;
using SoundBeam.Speakers.Discovery;

namespace SoundBeam.Tests;

/// <summary>The speakers this PC remembers: there at once, never gone because one search missed them.</summary>
public class SpeakerMemoryTests
{
    static NetDevice AirPlay(string host = "192.168.1.20", int port = 7000, string id = "airplay:LR", params (string, string)[] txt) =>
        new(id, "Living Room", NetProtocol.AirPlay2, host, port, txt.ToDictionary(x => x.Item1, x => x.Item2), Model: "Sonos Move 2");
    static NetDevice Cast(string host = "192.168.1.21") => new("cast:K", "Kitchen", NetProtocol.Cast, host, 8009, new Dictionary<string, string>());
    static readonly HashSet<string> Nothing = [];
    static readonly Func<string, bool> No = _ => false;

    [Fact]
    public void OneMissedSearchChangesNothing()
    {
        var m = new SpeakerMemory();
        Assert.True(m.Found([AirPlay(), Cast()]));
        Assert.Equal(["Kitchen", "Living Room"], m.Here.Select(g => g.Name).Order());
        Assert.False(m.Found([Cast()])); // no news
        Assert.False(m.Searched(new HashSet<string> { "cast:K" }, No));
        Assert.Equal(2, m.Here.Count);
        Assert.True(m.Searched(new HashSet<string> { "cast:K" }, No)); // the second time in a row it's gone
        Assert.Equal("Kitchen", Assert.Single(m.Here).Name);
        Assert.True(m.Found([AirPlay()]));
        Assert.Equal(2, m.Here.Count);
    }

    [Fact]
    public void ASpeakerThatPlaysIsNeverTakenOffTheList()
    {
        var m = new SpeakerMemory();
        m.Found([AirPlay()]);
        string id = m.Here[0].Id;
        for (int i = 0; i < 5; i++) m.Searched(Nothing, x => x == id);
        Assert.Single(m.Here);
    }

    [Fact]
    public void TomorrowItsBackBeforeAnySearch()
    {
        var m = new SpeakerMemory();
        m.Found([AirPlay(), Cast()]);
        string id = m.Here.First(g => g.Name == "Kitchen").Id;
        var next = new SpeakerMemory(m.ToSave());
        Assert.Empty(next.Here); // not shown until they answer
        Assert.Equal(["airplay:LR", "cast:K"], next.Unconfirmed(here: false, Nothing).Select(d => d.Id).Order());
        Assert.True(next.Found([Cast()])); // it answered at the address it had
        Assert.Equal(id, Assert.Single(next.Here).Id);
    }

    [Fact]
    public void ANewAddressIsStillTheSameSpeaker()
    {
        var m = new SpeakerMemory();
        m.Found([AirPlay()]);
        string id = m.Here[0].Id;
        Assert.True(m.Found([AirPlay(host: "192.168.1.77")]));
        Assert.Equal((id, "192.168.1.77"), (Assert.Single(m.Here).Id, m.Here[0].Options[0].Host));
        // someone else gets the old address
        m.Found([Cast("192.168.1.20")]);
        Assert.Equal(2, m.Here.Count);
        Assert.NotEqual(m.Here[0].Id, m.Here[1].Id);
    }

    static NetDevice Too(string host) => new("cast:LR", "Living Room", NetProtocol.Cast, host, 8009, new Dictionary<string, string>());
    static bool OneEach(SpeakerMemory m) => m.Here.Select(g => g.Id).Distinct().Count() == m.Here.Count;

    /// <summary>The router gave a speaker another address. Its two ways are heard there one after the other, and it's one speaker all along.</summary>
    [Fact]
    public void ASpeakerThatMovesTakesItsOtherWaysAlong()
    {
        var m = new SpeakerMemory();
        m.Found([AirPlay(), Too("192.168.1.20")]);
        string id = Assert.Single(m.Here).Id;
        m.Searched(new HashSet<string> { "airplay:LR", "cast:LR" }, No);
        m.Found([AirPlay(host: "192.168.1.77")]);
        Assert.Equal((id, "192.168.1.77"), (Assert.Single(m.Here).Id, m.Here[0].Options[0].Host));
        // Something still answers at the old address: that's someone else
        Assert.False(m.Found([Too("192.168.1.20")], asked: true));
        m.Found([Too("192.168.1.77")]);
        Assert.Equal((id, 2), (Assert.Single(m.Here).Id, m.Here[0].Options.Count));
    }

    /// <summary>One got the address of the other while that one was off. They were taken for one speaker then; now both are here.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TwoThatHadTheSameAddressArePutApart(bool firstComesFirst)
    {
        var m = new SpeakerMemory();
        m.Found([AirPlay()]);
        m.Searched(new HashSet<string> { "airplay:LR" }, No);
        m.Found([Cast("192.168.1.20")]);
        Assert.Single(m.Here);
        m.Searched(new HashSet<string> { "cast:K" }, No);
        for (int search = 0; search < 3; search++)
        {
            foreach (NetDevice d in firstComesFirst ? new[] { AirPlay(), Cast() } : [Cast(), AirPlay()])
            {
                m.Found([d]);
                Assert.True(OneEach(m));
            }
            Assert.Equal(["Kitchen", "Living Room"], m.Here.Select(g => g.Name));
            m.Searched(new HashSet<string> { "airplay:LR", "cast:K" }, No);
        }
        var next = new SpeakerMemory(m.ToSave());
        next.Found([AirPlay()], asked: true);
        next.Found([Cast()], asked: true);
        Assert.Equal((2, true), (next.Here.Count, OneEach(next)));
    }

    /// <summary>Whatever moves where, and whoever answers for it: no two speakers on the list are the same.</summary>
    [Fact]
    public void NoTwoAreEverTheSame()
    {
        var r = new Random(7);
        for (int home = 0; home < 300; home++)
        {
            var m = new SpeakerMemory();
            var at = Enumerable.Range(0, 4).ToArray();
            for (int search = 0; search < 12; search++)
            {
                if (r.Next(3) == 0) r.Shuffle(at);
                if (r.Next(4) == 0) at[r.Next(4)] = r.Next(6);
                var found = new HashSet<string>();
                for (int k = 0; k < 10; k++)
                {
                    int box = r.Next(4), way = r.Next(2);
                    NetDevice d = new($"{way}:{box}", "Box " + box, way == 0 ? NetProtocol.AirPlay2 : NetProtocol.Cast, "10.0.0." + (r.Next(5) == 0 ? r.Next(6) : at[box]), way == 0 ? 7000 : 8009, new Dictionary<string, string>());
                    m.Found([d], asked: r.Next(4) == 0);
                    found.Add(d.Id);
                    Assert.True(OneEach(m));
                }
                m.Searched(found, No);
                Assert.True(OneEach(m));
                if (r.Next(6) == 0) m = new SpeakerMemory(m.ToSave());
            }
        }
    }

    [Fact]
    public void HalfAnAnswerKeepsTheOtherHalf()
    {
        // A Sonos says it speaks AirPlay 2 and AirPlay 1 in two messages; a search that hears one must not forget the other,
        // or it would be tried the slow way (13 s) after a drop-out
        var m = new SpeakerMemory();
        m.Found([AirPlay(txt: ("raopport", "7011"))]);
        m.Found([AirPlay()]);
        Assert.Equal("7011", m.Here[0].Options[0].TxtValue("raopport"));
        m.Found([new NetDevice("airplay:LR", "Living Room", NetProtocol.AirPlay, "192.168.1.20", 7012, new Dictionary<string, string>())]);
        Assert.Equal((NetProtocol.AirPlay2, "7012"), (m.Here[0].Options[0].Protocol, m.Here[0].Options[0].TxtValue("raopport")));
    }

    [Fact]
    public void AnotherNetworkStartsEmpty()
    {
        var m = new SpeakerMemory();
        m.Found([AirPlay(), Cast()]);
        m.Left(No);
        Assert.Empty(m.Here);
        Assert.Equal(2, m.Unconfirmed(false, Nothing).Count);
    }
}

/// <summary>The one list: what it shows for headphones, speakers and this PC, whatever goes on.</summary>
public class OneListTests
{
    const string Buds = "A1B2C3D4E5F6", Move = "02AB5C112233";
    static readonly Output Pc = new("spk", "Speakers (Realtek)", OutputKind.Speakers, true), Monitor = new("hdmi", "Dell", OutputKind.Display, false);
    static readonly Dictionary<string, int> None = new();

    static Headset Bt(string mac, bool connected, bool worn = true) => new(mac, worn ? "Buds" : "Move 2", connected, []) { Worn = worn, OutputId = connected ? "out" + mac : null };
    static SpeakerView Net(string name, bool on = false, SpeakerState state = SpeakerState.Off) => new("net:" + name, name, on, state, null, 40, true, false, false) { Ids = ["airplay:" + name] };
    static Board Draw(IReadOnlyList<Output> outs, IReadOnlyList<Headset> hs, IReadOnlyList<SpeakerView> net, string? going = null, Hub.Move? moving = null, Peer? owner = null) =>
        Home.Draw(outs, hs, moving, _ => owner, net, going, new Dictionary<string, int> { ["spk"] = 30, ["out" + Buds] = 55 }, null, false);
    static string Text(Board b) => string.Join("; ", b.Places.Select(p => $"{p.Name}{(p.On ? "*" : "")}{(p.Busy ? "~" : "")}{(p.Volume is { } v ? " " + v : "")}{(p.Note is { } n ? $" ({n})" : "")}"));

    [Fact]
    public void ThisPc() => Assert.Equal("This PC* 30; Dell; Buds; Kitchen 40", Text(Draw([Pc, Monitor], [Bt(Buds, false)], [Net("Kitchen")])));

    [Fact]
    public void HeadphonesInUse() => Assert.Equal("This PC; Buds* 55; Kitchen 40",
        Text(Draw([Pc with { Default = false }, new("out" + Buds, "Buds", OutputKind.Headphones, true)], [Bt(Buds, true)], [Net("Kitchen")])));

    [Fact]
    public void ASpeakerInUse() => Assert.Equal("This PC; Buds; Kitchen* 40", Text(Draw([Pc], [Bt(Buds, false)], [Net("Kitchen", true, SpeakerState.Playing)])));

    [Fact]
    public void TheChoiceShowsAtOnce()
    {
        var b = Draw([Pc], [Bt(Buds, false)], [Net("Kitchen", true, SpeakerState.Playing)], going: "bt:" + Buds);
        Assert.Equal("This PC; Buds*~ (Connecting…); Kitchen", Text(b));
        Assert.Equal("This PC* 30; Buds; Kitchen", Text(Draw([Pc], [Bt(Buds, false)], [Net("Kitchen", true, SpeakerState.Playing)], going: "pc:spk")));
    }

    [Fact]
    public void HeadphonesOnThePhone()
    {
        var phone = new Peer("p") { Name = "Phone", Headsets = new Dictionary<string, bool> { [Buds] = true } };
        var b = Draw([Pc], [Bt(Buds, false)], [], owner: phone);
        Assert.Equal("This PC* 30; Buds (On Phone)", Text(b));
        Assert.Equal("Phone", b.Places[1].From);
        Assert.Equal("This PC* 30; Buds~ (Coming from Phone…)", Text(Draw([Pc], [Bt(Buds, false)], [], owner: phone, moving: new Hub.Move(Buds, "Coming from Phone…", false))));
        Assert.Equal("This PC* 30; Buds", Text(Draw([Pc], [Bt(Buds, false)], [], moving: new Hub.Move(Buds, "Connecting…", true)))); // a quiet try stays quiet
    }

    [Fact]
    public void OneSpeakerIsOneRow()
    {
        // The Move 2 over Bluetooth and over Wi-Fi: its two addresses differ only at the end
        var wifi = Net("Living Room") with { Ids = ["airplay:02:AB:5C:11:22:39"] };
        Assert.Equal("This PC* 30; Living Room 40", Text(Draw([Pc], [Bt(Move, false, worn: false)], [wifi])));
        Assert.Equal("This PC* 30; Move 2 (Bluetooth); Kitchen 40", Text(Draw([Pc], [Bt(Move, false, worn: false)], [Net("Kitchen")])));
        Assert.True(Home.SameDevice(Move, ["upnp:RINCON_02AB5C11223901400"]));
        Assert.False(Home.SameDevice(Move, ["airplay:02:AB:5C:12:22:39", "cast:1234"]));
    }

    /// <summary>A friend listens on their phone: this PC still plays, and says how both can be in step with a film.</summary>
    [Fact]
    public void AFriendListensToo()
    {
        var friend = Net("Friend", true, SpeakerState.Playing) with { IsPhone = true };
        var b = Draw([Pc], [Bt(Buds, false)], [friend]);
        Assert.Equal("This PC* 30; Buds; Friend* 40", Text(b));
        Assert.Equal(Home.WearSomeToo, b.Notice);
        Assert.Null(Draw([Pc], [Bt(Buds, false)], [friend with { On = false, State = SpeakerState.Off }]).Notice);
        // The picture waits for these already
        Assert.Null(Draw([Pc with { Default = false }, new("out" + Buds, "Buds", OutputKind.Headphones, true)], [Bt(Buds, true)], [friend]).Notice);
    }

    [Fact]
    public void WhatASpeakerIsDoing()
    {
        string Row(SpeakerView v) => Text(Draw([], [], [v]));
        Assert.Equal("K*~ 40 (Connecting…)", Row(Net("K", true, SpeakerState.Connecting)));
        Assert.Equal("K*~ 40 (Reconnecting…)", Row(Net("K", true, SpeakerState.Reconnecting)));
        Assert.Equal("K*~ 40 (Type the code it shows)", Row(Net("K", true, SpeakerState.NeedsPin)));
        Assert.Equal("K 40 (Phone plays here)", Row(Net("K") with { PeerName = "Phone" }));
        Assert.Equal("K 40 (Playing YouTube)", Row(Net("K") with { Doing = "YouTube" }));
        Assert.Equal("K 40 (It's switched off)", Row(Net("K") with { Problem = "It's switched off" }));
    }
}

/// <summary>A row of the list under a finger.</summary>
public class PlaceRowTests
{
    internal static void OnUi(Action what)
    {
        Exception? bad = null;
        var t = new Thread(() => { try { what(); } catch (Exception e) { bad = e; } });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (bad != null) throw new Xunit.Sdk.XunitException(bad.ToString());
    }

    static void Tap(System.Windows.UIElement e) => e.RaiseEvent(new System.Windows.Input.MouseButtonEventArgs(System.Windows.Input.Mouse.PrimaryDevice, 0, System.Windows.Input.MouseButton.Left)
        { RoutedEvent = System.Windows.UIElement.MouseLeftButtonUpEvent });

    [Theory]
    [InlineData(false, "Phone", 1)]
    [InlineData(true, "Phone", 2)] // "ask before moving": the first tap only asks
    [InlineData(true, null, 1)]    // nobody uses it: nothing to ask
    public void TapsUntilItMoves(bool ask, string? from, int taps) => OnUi(() =>
    {
        int chosen = 0;
        var r = new PlaceRow { AskFirst = () => ask };
        r.Chosen += _ => chosen++;
        r.Show(new Place("net:k", "Kitchen", PlaceKind.Speaker) { From = from, CanJoin = true }, false);
        for (int i = 1; i <= taps; i++)
        {
            Assert.Equal(0, chosen);
            Tap(r);
        }
        Assert.Equal(1, chosen);
    });

    [Fact]
    public void WhatPlaysAlreadyIsntChosenAgain() => OnUi(() =>
    {
        int chosen = 0;
        var r = new PlaceRow();
        r.Chosen += _ => chosen++;
        r.Show(new Place("net:k", "Kitchen", PlaceKind.Speaker) { On = true, CanJoin = true }, true);
        Tap(r);
        Assert.Equal(0, chosen);
    });
}

/// <summary>Letting go of a UPnP speaker (Sonos, DLNA) that another app has taken over meanwhile.</summary>
public class UpnpStopTests
{
    [Theory]
    [InlineData("http://10.0.0.2:5000/abc123/stream.wav", true)]
    [InlineData("x-rincon-mp3radio://10.0.0.2:5000/abc123/stream.aac", true)]
    [InlineData("", true)] // it can't say
    [InlineData("x-sonos-spotify:spotify%3atrack%3a1", false)]
    public void OnlyOurOwnMusicIsStopped(string plays, bool stops)
    {
        var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        var asked = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                using var c = await l.AcceptTcpClientAsync();
                var st = c.GetStream();
                var got = "";
                var buf = new byte[8192];
                while (!got.Contains("</s:Envelope>")) got += System.Text.Encoding.UTF8.GetString(buf, 0, await st.ReadAsync(buf));
                string action = System.Text.RegularExpressions.Regex.Match(got, @"#(\w+)""").Groups[1].Value;
                asked.Enqueue(action);
                string body = $"<s:Envelope><s:Body><u:{action}Response><CurrentURI>{plays}</CurrentURI></u:{action}Response></s:Body></s:Envelope>";
                await st.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
        });
        string url = $"http://127.0.0.1:{((System.Net.IPEndPoint)l.LocalEndpoint).Port}/av";
        Upnp.StopOurs(new UpnpRenderer("u", "Kitchen", "127.0.0.1", "", "", url, "urn:schemas-upnp-org:service:AVTransport:1", null, null), "abc123");
        l.Stop();
        Assert.Equal(stops ? ["GetMediaInfo", "Stop"] : ["GetMediaInfo"], asked);
    }
}

/// <summary>The settings, without a screen.</summary>
public class SettingsWindowTests
{
    static IEnumerable<System.Windows.DependencyObject> All(System.Windows.DependencyObject o) =>
        System.Windows.LogicalTreeHelper.GetChildren(o).OfType<System.Windows.DependencyObject>().SelectMany(c => All(c).Prepend(c));

    [Fact]
    public void ANewPairCode() => PlaceRowTests.OnUi(() =>
    {
        _ = System.Windows.Application.Current; // from here on WPF knows its own kind of address
        var (_, _, phone, pc) = HeadphonesFollowTests.Home();
        using var speakers = new PretendPc();
        var w = new SettingsWindow(pc.Settings, pc.Hub, speakers.Engine, () => { });
        var button = All(w).OfType<System.Windows.Controls.Button>().Single(b => System.Windows.Automation.AutomationProperties.GetName(b) == "Make a new code");
        void Click() => button.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        bool Says(string text) => All(w).OfType<System.Windows.Controls.TextBlock>().Any(t => t.Text.StartsWith(text));
        string first = pc.Settings.Code;
        Click();
        Assert.Equal(first, pc.Settings.Code); // the phone needs it too, so it asks
        Assert.True(Says("Make a new one?"));
        Click();
        string second = pc.Settings.Code;
        Assert.NotEqual(first, second);
        Assert.True(Says(second) && Says("That's the new one."));
        PretendPc.Until(() => pc.Hub.Peers.Count == 0); // another family now
        Click();
        Assert.NotEqual(second, pc.Settings.Code); // nobody to ask for: at once
        phone.Dispose(); pc.Dispose();
    });

    [Fact]
    public void ACopiedPairCodeStaysOutOfTheClipboardHistory() => PlaceRowTests.OnUi(() =>
    {
        var d = Ui.Secret("K7Q2-M9XP-4HDT");
        Assert.Equal("K7Q2-M9XP-4HDT", d.GetData(System.Windows.DataFormats.UnicodeText));
        foreach (string no in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
            Assert.Equal(new byte[4], ((MemoryStream)d.GetData(no)!).ToArray());
    });
}
