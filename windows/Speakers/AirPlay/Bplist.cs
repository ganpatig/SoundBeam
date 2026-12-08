using System.Buffers.Binary;
using System.Collections;
using System.Text;

namespace SoundBeam.Speakers.AirPlay;

/// <summary>
/// Minimal Apple binary property list (bplist00) encoder and decoder. Supports dictionaries with
/// string keys (kept in insertion order), arrays, strings, integers, reals, booleans, data and null.
/// Decoded integers come back as <see cref="long"/>, reals as <see cref="double"/>, dictionaries as
/// <see cref="Dictionary{TKey,TValue}"/> and arrays as <see cref="List{T}"/>.
/// </summary>
public static class Bplist
{
    // ---------------------------------------------------------------- encode

    public static byte[] Encode(object? root)
    {
        var objects = new List<object?>();
        var refs = new List<int[]?>();

        int Add(object? o)
        {
            int idx = objects.Count;
            objects.Add(o);
            refs.Add(null);
            switch (o)
            {
                case IEnumerable<KeyValuePair<string, object?>> map:
                {
                    var pairs = map.ToList();
                    var keyRefs = pairs.Select(p => Add(p.Key)).ToList();
                    var valRefs = pairs.Select(p => Add(p.Value)).ToList();
                    refs[idx] = keyRefs.Concat(valRefs).ToArray();
                    break;
                }
                case IList list when o is not byte[]:
                {
                    var r = new int[list.Count];
                    for (int i = 0; i < list.Count; i++) r[i] = Add(list[i]);
                    refs[idx] = r;
                    break;
                }
            }
            return idx;
        }
        Add(root);

        int refSize = objects.Count < 256 ? 1 : objects.Count < 65536 ? 2 : 4;
        var out_ = new MemoryStream();
        out_.Write("bplist00"u8);
        var offsets = new long[objects.Count];
        for (int i = 0; i < objects.Count; i++)
        {
            offsets[i] = out_.Length;
            WriteObject(out_, objects[i], refs[i], refSize);
        }
        long tableOffset = out_.Length;
        long maxOffset = offsets.Length == 0 ? 0 : offsets.Max();
        int offSize = maxOffset < 256 ? 1 : maxOffset < 65536 ? 2 : maxOffset < 4294967296L ? 4 : 8;
        foreach (long off in offsets) WriteSized(out_, off, offSize);
        for (int i = 0; i < 6; i++) out_.WriteByte(0);
        out_.WriteByte((byte)offSize);
        out_.WriteByte((byte)refSize);
        WriteSized(out_, objects.Count, 8);
        WriteSized(out_, 0, 8);
        WriteSized(out_, tableOffset, 8);
        return out_.ToArray();
    }

    private static void WriteSized(Stream s, long v, int size)
    {
        for (int i = size - 1; i >= 0; i--) s.WriteByte((byte)((v >> (8 * i)) & 0xFF));
    }

    private static void WriteMarker(Stream s, int type, int count)
    {
        if (count < 15)
        {
            s.WriteByte((byte)((type << 4) | count));
        }
        else
        {
            s.WriteByte((byte)((type << 4) | 0xF));
            WriteInt(s, count);
        }
    }

    private static void WriteInt(Stream s, long v)
    {
        if (v is >= 0 and <= 0xFF) { s.WriteByte(0x10); WriteSized(s, v, 1); }
        else if (v is >= 0 and <= 0xFFFF) { s.WriteByte(0x11); WriteSized(s, v, 2); }
        else if (v is >= 0 and <= 0xFFFFFFFFL) { s.WriteByte(0x12); WriteSized(s, v, 4); }
        else { s.WriteByte(0x13); WriteSized(s, v, 8); }
    }

    private static void WriteObject(Stream s, object? o, int[]? refs, int refSize)
    {
        switch (o)
        {
            case null: s.WriteByte(0x00); break;
            case bool b: s.WriteByte(b ? (byte)0x09 : (byte)0x08); break;
            case int i: WriteInt(s, i); break;
            case long l: WriteInt(s, l); break;
            case short sh: WriteInt(s, sh); break;
            case uint ui: WriteInt(s, ui); break;
            case double d: s.WriteByte(0x23); WriteSized(s, BitConverter.DoubleToInt64Bits(d), 8); break;
            case float f: s.WriteByte(0x23); WriteSized(s, BitConverter.DoubleToInt64Bits(f), 8); break;
            case byte[] data: WriteMarker(s, 0x4, data.Length); s.Write(data); break;
            case string str:
                if (str.All(c => c < 128))
                {
                    WriteMarker(s, 0x5, str.Length);
                    s.Write(Encoding.ASCII.GetBytes(str));
                }
                else
                {
                    WriteMarker(s, 0x6, str.Length);
                    s.Write(Encoding.BigEndianUnicode.GetBytes(str));
                }
                break;
            case IEnumerable<KeyValuePair<string, object?>>:
                WriteMarker(s, 0xD, refs!.Length / 2);
                foreach (int r in refs) WriteSized(s, r, refSize);
                break;
            case IList:
                WriteMarker(s, 0xA, refs!.Length);
                foreach (int r in refs) WriteSized(s, r, refSize);
                break;
            default:
                throw new ArgumentException("Unsupported plist type: " + o.GetType());
        }
    }

    // ---------------------------------------------------------------- decode

    public static object? Decode(byte[] data)
    {
        if (data.Length < 40 || Encoding.ASCII.GetString(data, 0, 8) != "bplist00")
            throw new FormatException("Not a binary plist");
        int t = data.Length - 32;
        int offSize = data[t + 6];
        int refSize = data[t + 7];
        int numObjects = (int)ReadSized(data, t + 8, 8);
        int top = (int)ReadSized(data, t + 16, 8);
        int tableOffset = (int)ReadSized(data, t + 24, 8);
        var offsets = new int[numObjects];
        for (int i = 0; i < numObjects; i++) offsets[i] = (int)ReadSized(data, tableOffset + i * offSize, offSize);
        return Parse(data, offsets, refSize, top, 0);
    }

    private static long ReadSized(byte[] d, int pos, int size)
    {
        long v = 0;
        for (int i = 0; i < size; i++) v = (v << 8) | d[pos + i];
        return v;
    }

    private static object? Parse(byte[] d, int[] offsets, int refSize, int idx, int depth)
    {
        if (depth > 64) throw new FormatException("plist too deep");
        int pos = offsets[idx];
        int marker = d[pos];
        int type = marker >> 4, info = marker & 0xF;
        pos++;

        int Count()
        {
            if (info != 0xF) return info;
            int n = 1 << (d[pos] & 0xF);
            int c = (int)ReadSized(d, pos + 1, n);
            pos += 1 + n;
            return c;
        }

        switch (type)
        {
            case 0x0: return info switch { 0x8 => false, 0x9 => true, _ => null };
            case 0x1: return ReadSized(d, pos, 1 << info);
            case 0x2:
                return info == 2
                    ? BitConverter.Int32BitsToSingle(BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(pos)))
                    : BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(pos)));
            case 0x3: return BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(d.AsSpan(pos)));
            case 0x4: { int c = Count(); return d.AsSpan(pos, c).ToArray(); }
            case 0x5: { int c = Count(); return Encoding.ASCII.GetString(d, pos, c); }
            case 0x6: { int c = Count(); return Encoding.BigEndianUnicode.GetString(d, pos, c * 2); }
            case 0x8: return ReadSized(d, pos, info + 1);
            case 0xA:
            {
                int c = Count();
                var list = new List<object?>(c);
                for (int i = 0; i < c; i++) list.Add(Parse(d, offsets, refSize, (int)ReadSized(d, pos + i * refSize, refSize), depth + 1));
                return list;
            }
            case 0xD:
            {
                int c = Count();
                var map = new Dictionary<string, object?>();
                for (int i = 0; i < c; i++)
                {
                    object? k = Parse(d, offsets, refSize, (int)ReadSized(d, pos + i * refSize, refSize), depth + 1);
                    object? v = Parse(d, offsets, refSize, (int)ReadSized(d, pos + (c + i) * refSize, refSize), depth + 1);
                    map[k?.ToString() ?? ""] = v;
                }
                return map;
            }
            default: return null;
        }
    }
}
