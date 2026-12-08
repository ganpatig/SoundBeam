using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using SoundBeam.Speakers;
using SoundBeam.Speakers.AirPlay;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Tests;

/// <summary>The parts of playing on speakers that work without a speaker: nothing here makes a sound.</summary>
public class SpeakerTests
{
    // ---- Encryption: Windows' cipher and BouncyCastle (older Windows 10) give the same bytes

    [Fact]
    public void ChaChaWorksTheSameWithAndWithoutWindows()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32), nonce = RandomNumberGenerator.GetBytes(12);
        byte[] aad = RandomNumberGenerator.GetBytes(13), plain = RandomNumberGenerator.GetBytes(1000);
        using var bc = new ChaChaKey(key, useWindows: false);
        byte[] sealed_ = bc.Seal(nonce, plain, aad);
        Assert.Equal(plain.Length + 16, sealed_.Length);
        Assert.Equal(plain, bc.Open(nonce, sealed_, aad));
        // An AirPlay retransmit seals the same packet with the same nonce again
        Assert.Equal(sealed_, bc.Seal(nonce, plain, aad));
        if (ChaCha20Poly1305.IsSupported)
        {
            using var raw = new ChaCha20Poly1305(key);
            byte[] ct = new byte[plain.Length], tag = new byte[16];
            raw.Encrypt(nonce, plain, ct, tag, aad);
            Assert.Equal(ct.Concat(tag).ToArray(), sealed_);
            using var os = new ChaChaKey(key, useWindows: true);
            Assert.Equal(sealed_, os.Seal(nonce, plain, aad));
            Assert.Equal(plain, os.Open(nonce, sealed_, aad));
        }
        sealed_[5] ^= 1;
        Assert.ThrowsAny<CryptographicException>(() => bc.Open(nonce, sealed_, aad));
    }

    // ---- The phone's rules for the music while the speakers are gone

    [Fact]
    public void MusicPausesAfterASecondAndCarriesOnWhenTheSpeakersAreBack()
    {
        var h = new MusicHold();
        Assert.Equal(MusicHold.Action.None, h.Update(0, 2, 0));
        Assert.Equal(MusicHold.Action.None, h.Update(1, 2, 1)); // one of two still plays: keep going
        Assert.Equal(MusicHold.Action.None, h.Update(2, 2, 2)); // both gone
        Assert.Equal(MusicHold.Action.None, h.Update(2.9, 2, 2));
        Assert.Equal(MusicHold.Action.Pause, h.Update(3, 2, 2));
        Assert.Equal(MusicHold.Action.None, h.Update(20, 2, 2));
        Assert.Equal(MusicHold.Action.Resume, h.Update(25, 2, 1)); // one is back within 30 s
        Assert.Equal(MusicHold.Action.None, h.Update(26, 2, 0));
    }

    [Fact]
    public void MusicStaysPausedAfterThirtySecondsAndStopsAfterFiveMinutes()
    {
        var h = new MusicHold();
        h.Update(0, 1, 1);
        Assert.Equal(MusicHold.Action.Pause, h.Update(1, 1, 1));
        Assert.Equal(MusicHold.Action.None, h.Update(30.9, 1, 1));
        Assert.Equal(MusicHold.Action.KeepPaused, h.Update(31, 1, 1));
        Assert.Equal(MusicHold.Action.None, h.Update(100, 1, 1));
        Assert.Equal(MusicHold.Action.Back, h.Update(120, 1, 0)); // back later: you press play
        Assert.Equal(MusicHold.Action.None, h.Update(121, 1, 0));

        h.Reset();
        h.Update(0, 1, 1);
        h.Update(1, 1, 1);
        h.Update(31, 1, 1);
        Assert.Equal(MusicHold.Action.None, h.Update(299.9, 1, 1));
        Assert.Equal(MusicHold.Action.Stop, h.Update(300, 1, 1));
        Assert.Equal(MusicHold.Action.None, h.Update(301, 1, 0));
    }

    // ---- Equalizer

    [Fact]
    public void FlatEqualizerLeavesTheSoundAlone()
    {
        var eq = new Equalizer(44100);
        eq.Set(Equalizer.Presets[0].Gains);
        float[] x = Sine(1000, 4410), y = (float[])x.Clone();
        eq.Process(y);
        Assert.Equal(x, y);
    }

    [Theory]
    [InlineData(5, 6f)]   // 1 kHz up 6 dB
    [InlineData(0, -9f)]  // 31 Hz down 9 dB
    [InlineData(9, 12f)]  // 16 kHz up 12 dB
    public void EachBandHasItsGainAtItsFrequency(int band, float db)
    {
        var gains = new float[10];
        gains[band] = db;
        var eq = new Equalizer(44100);
        eq.Set(gains);
        float[] x = Sine(Equalizer.Freqs[band], 2 * 44100), y = (float[])x.Clone();
        eq.Process(y);
        double preamp = -Math.Max(0, db) / 2; // half the biggest boost is taken back, against clipping
        double measured = 20 * Math.Log10(Rms(y, 44100) / Rms(x, 44100)); // the second second: settled
        Assert.InRange(measured, db + preamp - 0.1, db + preamp + 0.1);
        for (int i = 0; i < y.Length; i += 2) Assert.Equal(y[i], y[i + 1]); // both channels alike
    }

    [Fact]
    public void EqualizerGainsStopAtTwelveDecibels()
    {
        var eq = new Equalizer(44100);
        eq.Set([0, 0, 0, 0, 0, 30, 0, 0, 0, 0]);
        float[] x = Sine(1000, 2 * 44100), y = (float[])x.Clone();
        eq.Process(y);
        double measured = 20 * Math.Log10(Rms(y, 44100) / Rms(x, 44100));
        Assert.InRange(measured, 6 - 0.1, 6 + 0.1); // +12 dB with a 6 dB preamp
    }

    // ---- Recording

    [Fact]
    public void RecordingIsAProperWavFile()
    {
        string path = Path.Combine(Path.GetTempPath(), $"soundbeam-test-{Guid.NewGuid():N}.wav");
        try
        {
            short[] pcm = Enumerable.Range(0, 2 * 44100).Select(i => (short)(i % 1000 - 500)).ToArray();
            using (var rec = new WavRecorder(path))
            {
                rec.Write(pcm);
                rec.Write(pcm.AsSpan(0, 200));
                Assert.Equal(1 + 100.0 / 44100, rec.Length.TotalSeconds, 6);
            }
            byte[] f = File.ReadAllBytes(path);
            int data = (pcm.Length + 200) * 2;
            Assert.Equal(44 + data, f.Length);
            Assert.Equal("RIFF", Encoding.ASCII.GetString(f, 0, 4));
            Assert.Equal(36 + data, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(4)));
            Assert.Equal("WAVEfmt ", Encoding.ASCII.GetString(f, 8, 8));
            Assert.Equal(16, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(16)));
            Assert.Equal(1, BinaryPrimitives.ReadInt16LittleEndian(f.AsSpan(20)));       // PCM
            Assert.Equal(2, BinaryPrimitives.ReadInt16LittleEndian(f.AsSpan(22)));       // stereo
            Assert.Equal(44100, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(24)));
            Assert.Equal(44100 * 4, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(28)));
            Assert.Equal(4, BinaryPrimitives.ReadInt16LittleEndian(f.AsSpan(32)));
            Assert.Equal(16, BinaryPrimitives.ReadInt16LittleEndian(f.AsSpan(34)));
            Assert.Equal("data", Encoding.ASCII.GetString(f, 36, 4));
            Assert.Equal(data, BinaryPrimitives.ReadInt32LittleEndian(f.AsSpan(40)));
            Assert.Equal(pcm[..10], MemoryMarshal.Cast<byte, short>(f.AsSpan(44, 20)).ToArray());
        }
        finally { File.Delete(path); }
    }

    // ---- Song info

    [Fact]
    public void SongInfoForAirPlay()
    {
        byte[] d = AirPlayOutput.Dmap(new NowPlaying("Café", "Artist", null, 200, 10, 0, true, null));
        // "Café" is 5 bytes of UTF-8; the album is left empty
        byte[] expected = [.. "mlit"u8, 0, 0, 0, 35, .. "minm"u8, 0, 0, 0, 5, .. "Café"u8, .. "asar"u8, 0, 0, 0, 6, .. "Artist"u8, .. "asal"u8, 0, 0, 0, 0];
        Assert.Equal(expected, d);
    }

    [Theory]
    [InlineData("Song", "Band", "Band - Song")]
    [InlineData("Song", null, "Song")]
    [InlineData(null, "Band", "Band")]
    [InlineData(null, " ", "")]
    public void SongTitleOnTheSpeaker(string? title, string? artist, string expected) =>
        Assert.Equal(expected, new NowPlaying(title, artist, null, 0, 0, 0, false, null).DisplayTitle);

    [Fact]
    public void SongPositionMovesOnlyWhilePlaying()
    {
        var song = new NowPlaying("a", "b", null, 200, 10, 100, true, null);
        Assert.Equal(15, song.PositionAtTime(105), 6);
        Assert.Equal(10, (song with { Playing = false }).PositionAtTime(105), 6);
    }

    // ---- What Windows plays, as stereo

    [Fact]
    public unsafe void SurroundSoundFoldsDownToStereo()
    {
        // 5.1 as 32-bit float: front left, front right, centre, LFE, back left, back right
        var f = Format(0xFFFE, 6, 48000, 32, mask: 0x3F, isFloat: true);
        Assert.Equal((6, 48000, true, 4), (f.Channels, f.Rate, f.Float, f.Bytes));
        float[] frame = [0.1f, 0.2f, 0.3f, 0.9f, 0.4f, 0.5f];
        var lr = new float[2];
        fixed (float* p = frame) f.ToStereo((byte*)p, 1, lr);
        Assert.Equal(0.1 + 0.3 * 0.707 + 0.4 * 0.5, lr[0], 5); // centre at -3 dB, surrounds at half,
        Assert.Equal(0.2 + 0.3 * 0.707 + 0.5 * 0.5, lr[1], 5); // and the LFE left out
    }

    [Fact]
    public unsafe void SixteenAndTwentyFourBitSoundIsRead()
    {
        var f16 = Format(1, 2, 44100, 16);
        short[] s16 = [16384, -32768];
        var lr = new float[2];
        fixed (short* p = s16) f16.ToStereo((byte*)p, 1, lr);
        Assert.Equal(new[] { 0.5f, -1f }, lr);

        var f24 = Format(1, 2, 48000, 24);
        byte[] s24 = [0x00, 0x00, 0x40, 0x00, 0x00, 0xE0]; // 0.5 and -0.25, little-endian
        fixed (byte* p = s24) f24.ToStereo(p, 1, lr);
        Assert.Equal(new[] { 0.5f, -0.25f }, lr);

        var mono = Format(1, 1, 48000, 16);
        short[] m = [8192];
        fixed (short* p = m) mono.ToStereo((byte*)p, 1, lr);
        Assert.Equal(new[] { 0.25f, 0.25f }, lr);
    }

    /// <summary>A WAVEFORMATEX(TENSIBLE) as Windows hands it over.</summary>
    static unsafe LoopbackFeed.Format Format(ushort tag, int channels, int rate, int bits, uint mask = 0, bool isFloat = false)
    {
        var w = new byte[40];
        int block = channels * bits / 8;
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(0), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(2), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(4), rate);
        BinaryPrimitives.WriteInt32LittleEndian(w.AsSpan(8), rate * block);
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(12), (ushort)block);
        BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(14), (ushort)bits);
        if (tag == 0xFFFE)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(16), 22);
            BinaryPrimitives.WriteUInt16LittleEndian(w.AsSpan(18), (ushort)bits);
            BinaryPrimitives.WriteUInt32LittleEndian(w.AsSpan(20), mask);
            new Guid(isFloat ? "00000003-0000-0010-8000-00AA00389B71" : "00000001-0000-0010-8000-00AA00389B71").TryWriteBytes(w.AsSpan(24));
        }
        fixed (byte* p = w) return LoopbackFeed.Format.Read((IntPtr)p);
    }

    static float[] Sine(double freq, int frames, float amp = 0.25f)
    {
        var s = new float[frames * 2];
        for (int i = 0; i < frames; i++) s[2 * i] = s[2 * i + 1] = (float)(amp * Math.Sin(2 * Math.PI * freq * i / 44100));
        return s;
    }

    /// <summary>Of the left channel, from <paramref name="fromFrame"/> on.</summary>
    static double Rms(float[] lr, int fromFrame)
    {
        double sum = 0;
        int n = 0;
        for (int i = fromFrame; i < lr.Length / 2; i++, n++) sum += (double)lr[2 * i] * lr[2 * i];
        return Math.Sqrt(sum / n);
    }
}
