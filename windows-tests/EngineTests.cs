using SoundBeam.Speakers;
using SoundBeam.Speakers.Audio;
using static SoundBeam.Tests.PretendPc;

namespace SoundBeam.Tests;

/// <summary>The volume keys, all the way to a speaker over the network and back.</summary>
public class KeysToSpeakerTests
{
    [Theory]
    [InlineData(null)] // a speaker that never says its volume
    [InlineData(5)]
    [InlineData(150)]  // a Sonos Move 2
    [InlineData(600)]  // one that's slow to answer
    public void HoldingAKeyGoesStraightUp(int? echo)
    {
        using var pc = new PretendPc("Move");
        pc.Settings.Speakers.Volumes[pc.Id(0)] = 30;
        pc.Speakers[0].Echo = echo;
        pc.PlayOn(0);
        Thread.Sleep(300);
        int before = pc.Speakers[0].Sent.Count;
        for (int i = 0; i < 25; i++) // held for about a second
        {
            pc.Engine.PressVolume(1);
            Thread.Sleep(35);
        }
        Until(() => pc.Speakers[0].Volume == 80);
        var sent = pc.Speakers[0].Sent.Skip(before).Select(x => x.Volume).ToList();
        Assert.True(sent.SequenceEqual(sent.Order()), "went back: " + string.Join(" ", sent));
        Thread.Sleep(1200);
        Assert.Equal(80, pc.View(0).Volume);
        Assert.Equal(80, pc.Speakers[0].Volume);
        for (int i = 0; i < 10; i++) pc.Engine.PressVolume(-1);
        Until(() => pc.Speakers[0].Volume == 60);
        Thread.Sleep(900);
        Assert.Equal(60, pc.View(0).Volume);
    }

    [Fact]
    public void MuteAndBack()
    {
        using var pc = new PretendPc("Move");
        pc.Settings.Speakers.Volumes[pc.Id(0)] = 44;
        pc.PlayOn(0);
        KeyPicture? seen = null;
        pc.Engine.KeyPressed += p => seen = p;
        pc.Engine.PressMute();
        Until(() => pc.Speakers[0].Volume == 0);
        Assert.Equal(new KeyPicture("Move", 0, true, false), seen);
        Thread.Sleep(500);
        pc.Engine.PressMute();
        Until(() => pc.Speakers[0].Volume == 44);
        pc.Engine.PressMute();
        Until(() => pc.Speakers[0].Volume == 0);
        pc.Engine.PressVolume(1); // louder while muted: back to where it was, a step up
        Until(() => pc.Speakers[0].Volume == 46);
        Thread.Sleep(900);
        Assert.Equal(46, pc.View(0).Volume);
    }

    [Fact]
    public void SeveralSpeakersMoveTogether()
    {
        using var pc = new PretendPc("Left", "Right");
        pc.Settings.Speakers.Volumes[pc.Id(0)] = 40;
        pc.Settings.Speakers.Volumes[pc.Id(1)] = 60;
        pc.PlayOn(0);
        pc.Engine.Add(pc.Id(1));
        Until(() => pc.View(1).State == SpeakerState.Playing);
        for (int i = 0; i < 5; i++) pc.Engine.PressVolume(1);
        Until(() => pc.Speakers[0].Volume == 50 && pc.Speakers[1].Volume == 70);
        Thread.Sleep(900);
        Assert.Equal((50, 70), (pc.View(0).Volume, pc.View(1).Volume));
    }

    [Fact]
    public async Task TheSpeakersOwnButtonsCountAndArentSentBack()
    {
        using var pc = new PretendPc("Move");
        pc.Settings.Speakers.Volumes[pc.Id(0)] = 40;
        pc.PlayOn(0);
        Thread.Sleep(1000);
        int before = pc.Speakers[0].Sent.Count;
        await pc.Speakers[0].Press(55);
        Until(() => pc.View(0).Volume == 55);
        Thread.Sleep(300);
        Assert.Equal(before, pc.Speakers[0].Sent.Count);
        pc.Engine.PressVolume(1); // and the keys go on from there
        Until(() => pc.Speakers[0].Volume == 57);
    }
}

/// <summary>Choosing speakers, and what happens to the one before.</summary>
public class ChoosingTests
{
    [Fact]
    public void TheOldSpeakerPlaysUntilTheNewOneIsHeard()
    {
        using var pc = new PretendPc("Kitchen", "Living room");
        pc.PlayOn(0);
        Until(() => pc.Speakers[0].Packets > 20);
        pc.Engine.Play(pc.Id(1));
        // The list shows the choice at once
        Assert.True(pc.View(1).On);
        Assert.False(pc.View(0).On);
        Until(() => pc.View(1).State == SpeakerState.Playing);
        double heard = LoopbackFeed.Now;
        Until(() => !pc.Speakers[0].Playing);
        Assert.True(pc.Speakers[0].LastSound >= pc.Speakers[1].FirstSound, "a gap: the old one stopped before the new one had sound");
        Assert.InRange(LoopbackFeed.Now - heard, 0, 2);
        Assert.True(pc.Speakers[1].Playing);
        Assert.Equal(1, pc.Speakers[0].Sessions);
    }

    [Fact]
    public void ASpeakerThatRefusesLeavesTheOldOnePlaying()
    {
        using var pc = new PretendPc("Kitchen", "Living room");
        pc.PlayOn(0);
        pc.Speakers[1].Refuses = true;
        pc.Engine.Play(pc.Id(1));
        Until(() => pc.View(1).Problem != null);
        Assert.True(pc.View(0).On);
        Assert.Equal(SpeakerState.Playing, pc.View(0).State);
        Assert.False(pc.View(1).On);
        int n = pc.Speakers[0].Packets;
        Until(() => pc.Speakers[0].Packets > n + 20);
        Assert.Equal(1, pc.Speakers[0].Sessions);
    }

    [Fact]
    public void ChangingYourMindTwiceEndsWhereYouTappedLast()
    {
        using var pc = new PretendPc("Kitchen", "Living room", "Office");
        foreach (var s in pc.Speakers) s.SlowMs = 40;
        pc.PlayOn(0);
        pc.Engine.Play(pc.Id(1));
        Thread.Sleep(60);
        pc.Engine.Play(pc.Id(2));
        Thread.Sleep(30);
        pc.Engine.Play(pc.Id(0));
        Until(() => pc.View(0).State == SpeakerState.Playing && !pc.Speakers[1].Playing && !pc.Speakers[2].Playing);
        Thread.Sleep(800);
        Assert.Equal((true, false, false), (pc.View(0).On, pc.View(1).On, pc.View(2).On));
        Assert.Equal((true, false, false), (pc.Speakers[0].Playing, pc.Speakers[1].Playing, pc.Speakers[2].Playing));
        Assert.Equal(1, pc.Speakers[0].Sessions); // it never stopped
    }

    [Fact]
    public void TogetherAndApart()
    {
        using var pc = new PretendPc("Left", "Right");
        pc.PlayOn(0);
        pc.Engine.Add(pc.Id(1));
        Until(() => pc.View(1).State == SpeakerState.Playing);
        Thread.Sleep(300);
        Assert.True(pc.Speakers[0].Playing && pc.Speakers[1].Playing);
        pc.Engine.Remove(pc.Id(0));
        Until(() => !pc.Speakers[0].Playing);
        Assert.True(pc.Engine.Playing);
        pc.Engine.Remove(pc.Id(1));
        Until(() => !pc.Speakers[1].Playing && !pc.Engine.Playing);
    }

    [Fact]
    public void BackToThisPc()
    {
        using var pc = new PretendPc("Kitchen");
        pc.PlayOn(0);
        pc.Engine.PlayHere();
        Assert.False(pc.View(0).On);
        Until(() => !pc.Speakers[0].Playing);
        pc.PlayOn(0); // and again
        Assert.Equal(2, pc.Speakers[0].Sessions);
    }

    [Fact]
    public void ASpeakerThatDropsOutComesBack()
    {
        using var pc = new PretendPc("Kitchen");
        pc.PlayOn(0);
        Thread.Sleep(10_300); // a drop straight after connecting counts as a real problem
        pc.Speakers[0].Drop();
        Until(() => pc.View(0).State == SpeakerState.Reconnecting);
        Until(() => pc.View(0).State == SpeakerState.Playing, 12);
        Assert.Equal(2, pc.Speakers[0].Sessions);
    }

    [Fact]
    public void ANeverAnsweringSpeakerSaysSo()
    {
        using var pc = new PretendPc("Kitchen");
        pc.Speakers[0].Refuses = true;
        pc.Engine.Play(pc.Id(0));
        Until(() => pc.View(0) is { On: false, Problem: not null });
        Until(() => !pc.Engine.Playing);
        pc.Speakers[0].Refuses = false;
        pc.PlayOn(0);
        Assert.Null(pc.View(0).Problem);
    }

    [Fact]
    public void ListeningInABrowserNeedsNoSpeaker()
    {
        using var pc = new PretendPc();
        pc.Engine.SetListen(true);
        Until(() => pc.Engine.Listening && pc.Engine.Playing);
        pc.Engine.SetListen(false);
        Until(() => !pc.Engine.Playing);
    }

    [Fact]
    public async Task AnotherDeviceTakesASpeakerOrSetsItsVolume()
    {
        using var pc = new PretendPc("Left", "Right");
        pc.PlayOn(0);
        pc.Engine.Add(pc.Id(1));
        Until(() => pc.View(1).State == SpeakerState.Playing);
        pc.Engine.PeerSetsVolume([pc.Speakers[0].Device.Id], 33);
        Until(() => pc.Speakers[0].Volume == 33);
        Assert.True(await pc.Engine.PeerTakes([pc.Speakers[0].Device.Id], "Phone"));
        Until(() => !pc.Speakers[0].Playing);
        Assert.True(pc.Speakers[1].Playing);
        Assert.False(await pc.Engine.PeerTakes(["airplay:unknown"], "Phone"));
        Assert.True(await pc.Engine.PeerTakes([pc.Speakers[1].Device.Id], "Phone"));
        Until(() => !pc.Engine.Playing); // the last one: the music pauses and SoundBeam stops
        Assert.Contains("Phone", pc.Engine.Notice);
    }

    [Fact]
    public async Task ASpeakerIsFreeAtOnceAndThePcStaysSilentUntilItsMusicPaused()
    {
        using var pc = new PretendPc("Left", "Right");
        string[] left = [pc.Speakers[0].Device.Id];
        var paused = new TaskCompletionSource();
        pc.Pausing = paused.Task;
        pc.PlayOn(0);
        Until(() => pc.Engine.Quiet);
        Assert.True(await pc.Engine.PeerTakes(left, "Phone").WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.False(pc.Speakers[0].Playing);
        Assert.Contains("Phone", pc.Engine.Notice);
        Thread.Sleep(200);
        Assert.True(pc.Engine.Quiet); // although the music goes on for a moment
        paused.SetResult();
        Until(() => !pc.Engine.Playing && !pc.Engine.Quiet);

        // Another speaker chosen in that moment isn't stopped with it
        paused = new();
        pc.Pausing = paused.Task;
        pc.PlayOn(0);
        Until(() => pc.Engine.Quiet);
        Assert.True(await pc.Engine.PeerTakes(left, "Phone"));
        pc.Engine.Play(pc.Id(1));
        paused.SetResult();
        Until(() => pc.View(1).State == SpeakerState.Playing && pc.Engine.Quiet);
        Thread.Sleep(300);
        Assert.True(pc.Speakers[1].Playing && pc.Engine.Quiet);
    }

    [Fact]
    public async Task GoingToSleepFreesTheSpeakerAndNothingStartsOnWaking()
    {
        using var pc = new PretendPc("Left", "Right");
        var paused = new TaskCompletionSource();
        pc.Pausing = paused.Task;
        pc.PlayOn(0);
        Until(() => pc.Engine.Quiet);
        var asleep = Task.Run(pc.Engine.PcSleeps);
        Thread.Sleep(150);
        Assert.True(pc.Engine.Quiet && !asleep.IsCompleted); // not a sound from this PC before the music has paused
        Assert.False(pc.Speakers[0].Playing);                // the speaker is free at once: there may not be time for more
        paused.SetResult();
        await asleep.WaitAsync(TimeSpan.FromSeconds(1)); // Windows doesn't wait longer
        Assert.False(pc.Speakers[0].Playing || pc.Engine.Playing || pc.Engine.Quiet);
        int before = pc.Speakers[0].Sessions;
        Thread.Sleep(1_500); // awake again
        Assert.Equal((false, before), (pc.Speakers[0].Playing, pc.Speakers[0].Sessions));
        pc.PlayOn(0);        // one tap, as ever
        Until(() => pc.Engine.Quiet);

        // An app that doesn't pause doesn't hold it up
        pc.Pausing = new TaskCompletionSource().Task;
        await Task.Run(pc.Engine.PcSleeps).WaitAsync(TimeSpan.FromSeconds(1.8));
        Assert.False(pc.Speakers[0].Playing);
        pc.Engine.PcSleeps(); // nothing plays: nothing to do
        using var watch = new SleepWatch(() => { });
        Assert.True(watch.Registered); // Windows tells, also on a laptop with Modern Standby
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public void ThePcIsStillThereAfterAThousandQuickChoices(int seed)
    {
        using var pc = new PretendPc("A", "B", "C");
        foreach (var s in pc.Speakers) s.StopMs = 20;
        var r = new Random(seed);
        var longest = TimeSpan.Zero;
        string[] ids = [pc.Id(0), pc.Id(1), pc.Id(2)];
        for (int i = 0; i < 1000; i++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string id = ids[r.Next(3)];
            switch (r.Next(5))
            {
                case 0: pc.Engine.Play(id); break;
                case 1: pc.Engine.Add(id); break;
                case 2: pc.Engine.Remove(id); break;
                case 3: pc.Engine.PressVolume(r.Next(2) * 2 - 1); break;
                default: _ = pc.Engine.List(); break;
            }
            if (sw.Elapsed > longest) longest = sw.Elapsed;
            if (i % 40 == 0) Thread.Sleep(r.Next(60));
        }
        Assert.InRange(longest.TotalMilliseconds, 0, 250); // no call ever waits for a speaker
        pc.Engine.Play(ids[1]);
        try { Until(() => pc.View(1).State == SpeakerState.Playing && !pc.Speakers[0].Playing && !pc.Speakers[2].Playing, 15); }
        catch (Exception) { Assert.Fail(pc.Story); }
        Assert.True(pc.Speakers[1].Playing, pc.Story);
        pc.Engine.PlayHere();
        Until(() => pc.Speakers.All(s => !s.Playing));
        Assert.True(pc.Speakers.All(s => s.Overlaps == 0), pc.Story);
    }

    [Fact]
    public void AwayAndStraightBack()
    {
        // "This PC" and the speaker again before it was told to stop: the old "stop" must not silence the new playing
        using var pc = new PretendPc("Kitchen");
        pc.PlayOn(0);
        for (int i = 0; i < 6; i++)
        {
            pc.Speakers[0].SlowMs = i * 30;
            pc.Speakers[0].StopMs = 80; // as real ones do
            pc.Engine.PlayHere();
            pc.Engine.Play(pc.Id(0));
            Until(() => pc.View(0).State == SpeakerState.Playing);
            Thread.Sleep(250);
            Assert.True(pc.Speakers[0].Playing, pc.Story);
        }
        Assert.Equal(0, pc.Speakers[0].Overlaps);
    }
}
