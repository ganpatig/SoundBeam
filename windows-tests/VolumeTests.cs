using SoundBeam.Speakers;
using SoundBeam.Speakers.Streaming;
using Xunit;

namespace SoundBeam.Tests;

/// <summary>
/// The volume keys, against speakers that behave like real ones: they take a moment for every change and then say their
/// new volume, like the Move 2 whose answers used to pull the volume back while a key was held.
/// </summary>
public class VolumeTests
{
    /// <summary>
    /// A speaker on a made-up clock: a change reaches it after <paramref name="takes"/>, its answer comes back after
    /// <paramref name="answers"/>, and once more <paramref name="again"/> after that. Some say <paramref name="onlyNewest"/>:
    /// nothing of a change that's already followed by another.
    /// </summary>
    sealed class Room(double takes, double answers, int start, Func<int, int>? scale = null, double? again = null, bool onlyNewest = false)
    {
        int turns;
        readonly int from = start;
        double t;
        readonly List<(double At, Action Do)> due = [];
        public int Speaker;
        public readonly List<int> Sent = [], Shown = [];
        VolumeLink? link;
        public VolumeLink Link => link ??= new VolumeLink(() => t, from);

        public void At(double when, Action what) => due.Add((when, what));

        public void Press(int v)
        {
            if (Link.Choose(v)) SendNext();
            Shown.Add(Link.Value);
        }

        void SendNext()
        {
            if (Link.Take() is not { } v)
            {
                At(t + VolumeLink.Settle + 0.05, () => { if (Link.HearLate()) Shown.Add(Link.Value); });
                return;
            }
            Sent.Add(v);
            At(t + takes, () =>
            {
                Turn(scale?.Invoke(v) ?? v);
                SendNext();
            });
        }

        /// <summary>The speaker's volume changes (sent there, or its own buttons), and it says so a moment later.</summary>
        public void Turn(int v)
        {
            Speaker = v;
            int turn = ++turns;
            void Say() { if ((!onlyNewest || turn == turns) && Link.Hear(v)) Shown.Add(Link.Value); }
            At(t + answers, Say);
            if (again is { } more) At(t + answers + more, Say);
        }

        public void Run(double until)
        {
            while (due.Where(d => d.At <= until).OrderBy(d => d.At).Select(d => ((double, Action)?)d).FirstOrDefault() is { } next)
            {
                due.Remove(next);
                t = Math.Max(t, next.Item1);
                next.Item2();
            }
            t = until;
        }
    }

    [Theory]
    [InlineData(0.02, 0.05)]
    [InlineData(0.04, 0.25)]
    [InlineData(0.15, 0.6)]
    [InlineData(0.5, 1.2)]
    public void AHeldKeyNeverJumpsBack(double takes, double answers)
    {
        // What the log of 0.9.0 shows on a Move 2: 80, 80, 78, 80, 80... while the key was held down
        var r = new Room(takes, answers, 80);
        for (int i = 0; i < 25; i++) { int press = i; r.At(1 + press * 0.033, () => r.Press(r.Link.Value - 2)); }
        r.Run(12);
        Assert.Equal(30, r.Link.Value);
        Assert.Equal(30, r.Speaker);
        Assert.Equal(r.Shown.OrderByDescending(v => v), r.Shown); // down, down, down: never up again on the way
        Assert.Equal(25, r.Shown.Distinct().Count());             // and every press counted
    }

    [Fact]
    public void AnyMixOfPressesEndsWhereTheUserLeftIt()
    {
        for (int seed = 0; seed < 3000; seed++)
        {
            var rnd = new Random(seed);
            // Some speakers round the volume to their own scale
            int off = rnd.Next(3) - 1;
            double? again = seed % 2 == 0 ? null : rnd.NextDouble() * 0.5; // some say everything twice
            int want = (seed % 3) switch { 0 => 50, 1 => 98, _ => 2 };     // near the ends the same value goes out again and again
            var r = new Room(0.01 + rnd.NextDouble() * 0.4, 0.02 + rnd.NextDouble() * 1.5, want, v => Math.Clamp(v + (v % 7 == 0 ? off : 0), 0, 100), again, seed % 5 == 0);
            double t = 1;
            for (int i = 0; i < 40; i++)
            {
                t += rnd.NextDouble() < 0.7 ? 0.033 : rnd.NextDouble() * 2;
                int by = rnd.Next(2) == 0 ? 2 : -2;
                r.At(t, () => { Assert.InRange(Math.Abs(r.Link.Value - want), 0, 1); r.Press(want = Math.Clamp(r.Link.Value + by, 0, 100)); });
            }
            r.Run(t + 10);
            Assert.InRange(Math.Abs(r.Link.Value - want), 0, 1);
            Assert.InRange(Math.Abs(r.Speaker - want), 0, 1);
        }
    }

    [Fact]
    public void TheSpeakersOwnButtonsAreFollowedAndNotSentBack()
    {
        var r = new Room(0.05, 0.1, 40);
        for (int i = 1; i <= 6; i++) { int v = 40 + i * 2; r.At(1 + i * 0.1, () => r.Turn(v)); }
        r.Run(5);
        Assert.Equal(52, r.Link.Value);
        Assert.Equal([42, 44, 46, 48, 50, 52], r.Shown);
        Assert.Empty(r.Sent);
    }

    [Fact]
    public void AButtonOnTheSpeakerRightAfterAKeyCounts()
    {
        var r = new Room(0.05, 0.1, 40);
        r.At(1, () => r.Press(50));
        r.At(1.3, () => r.Turn(70)); // too soon to tell from an answer: it's looked at again
        r.Run(5);
        Assert.Equal(70, r.Link.Value);
        Assert.Equal([50], r.Sent);
    }

    [Theory]
    [InlineData(5, null)]
    [InlineData(2, null)]
    [InlineData(5, 0.3)]
    [InlineData(2, 0.3)]
    public void AButtonOnTheSpeakerCountsEvenAtAVolumeItJustHad(int step, double? again)
    {
        foreach (bool onlyNewest in new[] { false, true })
            foreach (int atTheTop in new[] { 0, 5 })
            {
                var r = new Room(0.02, 0.1, 100, again: again, onlyNewest: onlyNewest);
                for (int i = 0; i < atTheTop; i++) r.At(0.75 + i * 0.05, () => r.Press(100));                  // held up, though it can't go higher
                for (int i = 1; i <= 8; i++) { int v = 100 - i * step; r.At(1 + i * 0.05, () => r.Press(v)); } // held down
                r.At(2.6, () => r.Turn(100 - 3 * step));                                                       // and then its own knob, back to a volume on the way
                r.Run(6);
                Assert.Equal(100 - 3 * step, r.Link.Value);
                Assert.Equal(100 - 8 * step, r.Sent[^1]);
            }
    }

    [Fact]
    public void OnlyTheNewestValueWaitsForASlowSpeaker()
    {
        var r = new Room(0.5, 0.1, 50);
        for (int i = 1; i <= 50; i++) { int v = 50 + i; r.At(1 + i * 0.01, () => r.Press(v)); } // a slider pulled up in half a second
        r.Run(6);
        Assert.Equal(100, r.Speaker);
        Assert.InRange(r.Sent.Count, 2, 4);
    }

    [Fact]
    public void AGroupKeepsItsBalancePastTheEnds()
    {
        var g = new VolumeGroup();
        var v = new Dictionary<string, int> { ["kitchen"] = 10, ["bath"] = 30 };
        for (int i = 0; i < 40; i++) v = g.Move(v, -2, i * 0.05);
        Assert.Equal(0, v["kitchen"]);
        Assert.Equal(0, v["bath"]);
        v = g.Move(v, 2, 2.1); // the way back starts with the first press
        Assert.Equal(2, v["bath"]);
        for (int i = 0; i < 14; i++) v = g.Move(v, 2, 2.2 + i * 0.05);
        Assert.Equal((10, 30), (v["kitchen"], v["bath"]));
        // Someone moved one of them: that's the new balance
        v["kitchen"] = 50;
        v = g.Move(v, 10, 3);
        Assert.Equal((60, 40), (v["kitchen"], v["bath"]));
    }

    [Fact]
    public void AnAnswerToAnOlderQuestionSaysNothing()
    {
        // The speaker was asked for its volume, a key was pressed, and only then the old volume came back, even seconds later
        double t = 0;
        var v = new VolumeLink(() => t);
        v.TakeOver(40);
        int asked = v.Changes;
        Assert.True(v.Choose(42));
        Assert.Equal(42, v.Take());
        Assert.Null(v.Take());
        t = 5;
        Assert.False(v.Hear(40, asked));
        Assert.Equal(42, v.Value);
        Assert.True(v.Hear(40, v.Changes)); // asked again it still says 40: someone turned it down
        Assert.Equal(40, v.Value);
    }
}
