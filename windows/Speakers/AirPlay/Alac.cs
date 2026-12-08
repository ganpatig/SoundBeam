namespace SoundBeam.Speakers.AirPlay;

/// <summary>
/// Produces ALAC frames in "escape" (uncompressed / verbatim) mode, which every ALAC decoder accepts.
/// This keeps the stream lossless without needing a full ALAC encoder.
/// </summary>
public static class Alac
{
    public const int FramesPerPacket = 352;

    /// <summary>Encodes <paramref name="frames"/> stereo 16-bit frames (interleaved) starting at <paramref name="offset"/>.</summary>
    public static byte[] EncodeVerbatim(ReadOnlySpan<short> pcm, int offset, int frames)
    {
        var w = new BitWriter(3 + frames * 4 + 2);
        w.Write(1, 3);      // element type: CPE (channel pair)
        w.Write(0, 4);      // element instance tag
        w.Write(0, 12);     // unused
        bool partial = frames != FramesPerPacket;
        w.Write(partial ? 1 : 0, 1);   // has explicit sample count
        w.Write(0, 2);      // bytes shifted
        w.Write(1, 1);      // escape flag: uncompressed
        if (partial) w.Write(frames, 32);
        for (int i = 0; i < frames * 2; i++) w.Write(pcm[offset + i] & 0xFFFF, 16);
        w.Write(7, 3);      // ID_END
        return w.ToArray();
    }

    private sealed class BitWriter(int capacity)
    {
        private readonly byte[] _buf = new byte[capacity + 8];
        private int _bitPos;

        public void Write(int value, int bits)
        {
            for (int i = bits - 1; i >= 0; i--)
            {
                if (((uint)value >> i & 1) == 1) _buf[_bitPos >> 3] |= (byte)(0x80 >> (_bitPos & 7));
                _bitPos++;
            }
        }

        public byte[] ToArray() => _buf.AsSpan(0, (_bitPos + 7) >> 3).ToArray();
    }
}
