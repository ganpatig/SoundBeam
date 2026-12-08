namespace SoundBeam.Speakers.AirPlay;

/// <summary>HomeKit-style TLV8 encoding (values over 255 bytes are split into consecutive fragments).</summary>
public static class Tlv8
{
    public const int Method = 0;
    public const int Identifier = 1;
    public const int Salt = 2;
    public const int PublicKey = 3;
    public const int Proof = 4;
    public const int EncryptedData = 5;
    public const int State = 6;
    public const int Error = 7;
    public const int Signature = 10;
    public const int Flags = 19;

    public static byte[] Encode(params (int Type, byte[] Value)[] items)
    {
        var out_ = new MemoryStream();
        foreach (var (type, value) in items)
        {
            if (value.Length == 0)
            {
                out_.WriteByte((byte)type);
                out_.WriteByte(0);
                continue;
            }
            int off = 0;
            while (off < value.Length)
            {
                int len = Math.Min(255, value.Length - off);
                out_.WriteByte((byte)type);
                out_.WriteByte((byte)len);
                out_.Write(value, off, len);
                off += len;
            }
        }
        return out_.ToArray();
    }

    public static Dictionary<int, byte[]> Decode(byte[] data)
    {
        var result = new Dictionary<int, byte[]>();
        int pos = 0, lastType = -1;
        while (pos + 2 <= data.Length)
        {
            int type = data[pos], len = data[pos + 1];
            pos += 2;
            if (pos + len > data.Length) break;
            byte[] value = data.AsSpan(pos, len).ToArray();
            pos += len;
            result[type] = type == lastType && result.TryGetValue(type, out byte[]? prev) ? [.. prev, .. value] : value;
            lastType = type;
        }
        return result;
    }

    public static byte[] Byte(int v) => [(byte)v];
}
