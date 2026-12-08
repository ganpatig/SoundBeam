using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SoundBeam.Speakers.Audio;

/// <summary>Records what goes to the speakers as a 16-bit 44.1 kHz stereo WAV file, like the phone.</summary>
public sealed class WavRecorder : IDisposable
{
    private const int Rate = 44100;
    private readonly FileStream _file;
    private readonly object _gate = new();
    private long _dataBytes;
    private bool _closed;

    public WavRecorder(string path)
    {
        Path = path;
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read, 1 << 16);
        _file.Write(Header(0));
    }

    public string Path { get; }

    public DateTime Started { get; } = DateTime.Now;

    public TimeSpan Length => TimeSpan.FromSeconds(Interlocked.Read(ref _dataBytes) / 4.0 / Rate);

    /// <summary>A new file in Music\SoundBeam named after the time.</summary>
    public static WavRecorder CreateInMusic() => new(System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "SoundBeam", $"SoundBeam {DateTime.Now:yyyy-MM-dd HH.mm.ss}.wav"));

    public void Write(ReadOnlySpan<short> pcm)
    {
        lock (_gate)
        {
            if (_closed) return;
            // WAV files stop at 4 GB (about 6.7 hours); stop there rather than write a broken file.
            if (_dataBytes + pcm.Length * 2L > uint.MaxValue - 64) return;
            _file.Write(MemoryMarshal.AsBytes(pcm));
            Interlocked.Add(ref _dataBytes, pcm.Length * 2L);
        }
    }

    private static byte[] Header(long dataBytes)
    {
        var h = new byte[44];
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), (uint)(36 + dataBytes));
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);       // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), 2);       // stereo
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), Rate);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), Rate * 4);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), 4);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), (uint)dataBytes);
        return h;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            try
            {
                _file.Position = 0;
                _file.Write(Header(_dataBytes));
            }
            finally { _file.Dispose(); }
        }
    }
}
