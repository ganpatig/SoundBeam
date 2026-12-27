using System.Net;
using System.Net.Sockets;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Live;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Streaming;
using Xunit;

namespace SoundBeam.Tests;

/// <summary>The way without waiting: this PC's sound for a phone that listens to a film.</summary>
public class DirectSoundTests
{
    /// <summary>Windows hands over a packet every 10 ms, with a tone in it, or with its own kind of silence.</summary>
    sealed class Windows(int rate)
    {
        public readonly DirectSound Direct = new();
        public readonly Equalizer Eq = new(LoopbackFeed.Rate);
        public readonly List<PcmBlock> Sent = new();
        public double Now = 100;
        long at;

        public void Tone(int packets, float loud = 0.25f, double hz = 1000)
        {
            for (int k = 0; k < packets; k++)
            {
                var s = new float[rate / 100 * 2];
                for (int i = 0; i < s.Length / 2; i++) s[2 * i] = s[2 * i + 1] = loud * (float)Math.Sin(2 * Math.PI * hz * (at + i) / rate);
                Give(s);
            }
        }

        public void Quiet(int packets)
        {
            for (int k = 0; k < packets; k++) Give(Enumerable.Range(0, rate / 100 * 2).Select(i => (i % 5 - 2 > 0 ? 1 : 0) / 32768f).ToArray());
        }

        public void Nothing(int turns) { for (int k = 0; k < turns; k++) { Now += 0.01; Direct.Idle(Now, Sent.Add); } }

        void Give(float[] s)
        {
            at += s.Length / 2;
            Now += 0.01;
            Direct.Take(s, rate, Now - 0.01, Now, Eq, Sent.Add);
        }

        public int Frames => Sent.Sum(b => b.Frames);
        public double Loud(int skip = 0) => Math.Sqrt(Sent.Skip(skip).SelectMany(b => b.Pcm).Average(v => (double)v * v) * 2) / 32768;
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void EveryPacketGoesOutAtOnceAndUnchanged(int rate)
    {
        var w = new Windows(rate);
        for (int k = 1; k <= 50; k++)
        {
            w.Tone(1);
            Assert.Equal(k, w.Sent.Count);
            Assert.Equal((rate, rate / 100), (w.Sent[^1].Rate, w.Sent[^1].Frames));
        }
        Assert.Equal(0.25, w.Loud(), 3);
        double worst = 0;
        short[] all = w.Sent.SelectMany(b => b.Pcm).ToArray();
        for (int i = 0; i < all.Length / 2; i++) worst = Math.Max(worst, Math.Abs(all[2 * i] - 0.25 * 32767 * Math.Sin(2 * Math.PI * 1000 * i / rate)));
        Assert.True(worst < 1.1, $"{worst}");
    }

    [Theory]
    [InlineData(96000)]
    [InlineData(192000)]
    [InlineData(88200)]
    public void FastSoundCardsSendNoMoreThanItTakes(int rate)
    {
        var w = new Windows(rate);
        w.Tone(200);
        Assert.Equal(200, w.Sent.Count); // each packet goes out when it comes, all of it but what the filter still needs
        Assert.All(w.Sent, b => Assert.Equal(48000, b.Rate));
        Assert.InRange(w.Frames, 95_900, 96_000);
        Assert.Equal(0.25, w.Loud(5), 2);
        short[] all = w.Sent.Skip(5).SelectMany(b => b.Pcm).ToArray();
        int up = Enumerable.Range(1, all.Length / 2 - 1).Count(i => all[2 * i - 2] < 0 && all[2 * i] >= 0);
        Assert.InRange(up, 1948, 1952); // still 1000 Hz, without a seam
    }

    /// <summary>A film that's paused sends nothing after two seconds, whether Windows hands over silence or nothing at all.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void APausedFilmRests(bool windowsGoesOn)
    {
        var w = new Windows(48000);
        w.Tone(100);
        Assert.True(w.Direct.Plays(w.Now));
        int before = w.Frames;
        if (windowsGoesOn) w.Quiet(195); else w.Nothing(195);
        Assert.InRange(w.Frames - before, 90_000, 97_000); // the listener's sound ends in silence, and doesn't tear off
        int silent = w.Frames;
        if (windowsGoesOn) w.Quiet(2_000); else w.Nothing(2_000);
        Assert.InRange(w.Frames - silent, 0, 3_000);
        Assert.False(w.Direct.Plays(w.Now));
        int count = w.Sent.Count;
        w.Tone(1);
        Assert.Equal(count + 1, w.Sent.Count); // and starts with the first sound
    }

    [Fact]
    public void ALatePacketIsNoPause()
    {
        var w = new Windows(48000);
        w.Tone(100);
        w.Nothing(2);
        Assert.Equal(48_000, w.Frames);
    }

    [Fact]
    public void TheEqualizerCounts()
    {
        var w = new Windows(48000);
        w.Tone(50);
        double flat = w.Loud(20);
        w.Eq.Set([0, 0, 0, 0, 0, -12, 0, 0, 0, 0]);
        w.Sent.Clear();
        w.Tone(50);
        Assert.InRange(20 * Math.Log10(w.Loud(20) / flat), -14, -8);
        w.Eq.Set([0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        w.Sent.Clear();
        w.Tone(50);
        Assert.Equal(flat, w.Loud(20), 3);
    }

    // ------------------------------------------------------------------ what goes out

    sealed class Phone : IDisposable
    {
        readonly Socket socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        public Phone() { socket.Bind(new IPEndPoint(IPAddress.Loopback, 0)); socket.ReceiveTimeout = 60; }
        public int Port => ((IPEndPoint)socket.LocalEndPoint!).Port;

        /// <summary>All that comes until nothing does for a moment.</summary>
        public List<LiveProtocol.Packet> Got(double seconds = 0)
        {
            var got = new List<LiveProtocol.Packet>();
            var buf = new byte[4096];
            double end = LoopbackFeed.Now + seconds;
            while (true)
                try { got.Add(LiveProtocol.Decode(buf.AsSpan(0, socket.Receive(buf)))!); }
                catch (SocketException) { if (LoopbackFeed.Now >= end) return got; }
        }
        /// <summary>The PC has begun to send: it says its name first.</summary>
        public void Greeted() => PretendPc.Until(() => Got().Any(p => p.Type == LiveProtocol.TypeInfo));
        public void Dispose() => socket.Dispose();
    }

    static NetworkSession Session(Func<int?>? due = null) => new(new NetworkSessionOptions
    {
        Clock = () => LoopbackFeed.Now, Identity = PairingIdentity.Create(), SenderName = "Test PC", PictureDue = due ?? (() => null),
    });

    static PcmBlock Block(short value, int frames = 480, int rate = 48000) => new(Enumerable.Repeat(value, frames * 2).ToArray(), LoopbackFeed.Now, rate);

    [Fact]
    public void AFriendsPhoneGetsItAtOnceAndATvAsBefore()
    {
        using var phone = new Phone();
        using var tv = new Phone();
        using var session = Session();
        Assert.False(session.Hurry);
        session.Add("tv", new NetDevice("receiver:1", "TV", NetProtocol.Receiver, "127.0.0.1", tv.Port, new Dictionary<string, string> { ["live"] = "1" }), 100, 0);
        Assert.False(session.Hurry);
        session.Add("phone", new NetDevice("live:1", "Friend", NetProtocol.Live, "127.0.0.1", phone.Port, new Dictionary<string, string>()), 100, 0);
        Assert.True(session.Hurry);
        phone.Greeted();
        tv.Greeted();
        session.WriteAtOnce(Block(1000));
        session.Write(new PcmBlock(Enumerable.Repeat((short)2000, 882).ToArray(), LoopbackFeed.Now));
        var atPhone = phone.Got().Where(p => p.Type == LiveProtocol.TypeAudio).ToList();
        var atTv = tv.Got(0.1).Where(p => p.Type == LiveProtocol.TypeAudio).ToList();
        // All of the packet, in two halves: nothing is kept for the next one
        Assert.Equal([240, 240], atPhone.Select(p => p.Pcm.Length / 2));
        Assert.All(atPhone, p => Assert.Equal((48000, (short)1000), (p.SampleRate, p.Pcm[0])));
        Assert.Equal(441, atTv.Sum(p => p.Pcm.Length / 2));
        Assert.All(atTv, p => Assert.Equal((44100, (short)2000), (p.SampleRate, p.Pcm[0])));
    }

    [Fact]
    public void ThePhoneHearsWhenThePictureShows()
    {
        using var phone = new Phone();
        int? due = null;
        using var session = Session(() => due);
        session.Add("phone", new NetDevice("live:1", "Friend", NetProtocol.Live, "127.0.0.1", phone.Port, new Dictionary<string, string>()), 100, 0);
        Assert.DoesNotContain(phone.Got(0.3), p => p.Type == LiveProtocol.TypeDue);
        due = -5;
        Assert.Equal("-5", phone.Got(1.3).First(p => p.Type == LiveProtocol.TypeDue).Text);
        due = 170; // Bluetooth headphones on this PC
        Assert.Equal("170", phone.Got(1.3).Last(p => p.Type == LiveProtocol.TypeDue).Text);
    }

    [Fact]
    public void ADelayStillCounts()
    {
        using var phone = new Phone();
        using var session = Session();
        var o = session.Add("phone", new NetDevice("live:1", "Friend", NetProtocol.Live, "127.0.0.1", phone.Port, new Dictionary<string, string>()), 100, 0.15);
        phone.Greeted();
        double t0 = LoopbackFeed.Now, first = 0;
        session.WriteAtOnce(Block(700));
        while (first == 0 && LoopbackFeed.Now - t0 < 2) if (phone.Got().Any(p => p.Type == LiveProtocol.TypeAudio && p.Pcm.Contains((short)700))) first = LoopbackFeed.Now - t0;
        Assert.InRange(first, 0.15, 0.6);
        Assert.Equal(0.15, o.DelaySeconds, 3);
    }
}
