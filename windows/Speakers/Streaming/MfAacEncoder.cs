using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace SoundBeam.Speakers.Streaming;

/// <summary>
/// AAC-LC encoder using the Media Foundation AAC encoder that ships with Windows. Takes 44.1 kHz
/// stereo 16-bit PCM and produces ADTS frames (what Sonos, HEOS and Chromecast expect from an
/// "audio/aac" stream). COM is called through raw vtable slots, so no interop library is needed.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe class MfAacEncoder : IAacEncoder
{
    public const int SampleRate = 44100;
    public const int Channels = 2;
    public const int BytesPerSecond = 24000;   // 192 kbit/s

    private static readonly Guid ClsidAacEncoder = new("93AF0C51-2275-45d2-A35B-F2BA21CAED00");
    private static readonly Guid IidTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid BlockAlignment = new("322de230-9eeb-43bd-ab7a-ff412251541d");
    private static readonly Guid AvgBytesPerSecond = new("1aab75c8-cfef-451c-ab95-ac034b8e1731");
    private static readonly Guid NumChannels = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid SamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");
    private static readonly Guid AacPayloadType = new("bfbabe79-7434-4d1c-94f0-72a3b9e17188");
    private static readonly Guid AacProfileLevel = new("7632f0e6-9538-4d61-acda-ea29c8c14456");
    private static readonly Guid AudioMajor = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid AacSubtype = new("00001610-0000-0010-8000-00aa00389b71");
    private static readonly Guid PcmSubtype = new("00000001-0000-0010-8000-00aa00389b71");

    private const int MfVersion = 0x20070;
    private const uint NotifyBeginStreaming = 0x10000000, NotifyStartOfStream = 0x10000003, CommandDrain = 1;
    private const int NeedMoreInput = unchecked((int)0xC00D6D72);
    private const uint ProvidesSamples = 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputStreamInfo
    {
        public uint Flags;
        public uint Size;
        public uint Alignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OutputDataBuffer
    {
        public uint StreamId;
        public IntPtr Sample;
        public uint Status;
        public IntPtr Events;
    }

    [DllImport("mfplat.dll")] private static extern int MFStartup(int version, int flags);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IntPtr type);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IntPtr sample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(int maxLength, out IntPtr buffer);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr reserved, int coinit);
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, int context, in Guid iid, out IntPtr obj);

    private static readonly Lazy<bool> Started = new(() => MFStartup(MfVersion, 0) >= 0);

    private IntPtr _mft;
    private readonly int _outSize;
    private readonly bool _mftProvides;
    private long _time;   // 100 ns units
    private readonly byte[] _frame = new byte[8192];

    public MfAacEncoder()
    {
        CoInitializeEx(IntPtr.Zero, 0);   // COINIT_MULTITHREADED; fine if the thread already has COM.
        if (!Started.Value) throw new IOException("Media Foundation is not available");
        Check(CoCreateInstance(ClsidAacEncoder, IntPtr.Zero, 1, IidTransform, out _mft), "create AAC encoder");
        try
        {
            IntPtr output = MediaType(AacSubtype, AvgBytesPerSecond, BytesPerSecond);
            try
            {
                SetUInt32(output, AacPayloadType, 0);         // raw AAC; ADTS headers are added here
                SetUInt32(output, AacProfileLevel, 0x29);     // AAC LC
                Check(Call(_mft, 16, 0, output, 0), "set AAC output type");
            }
            finally
            {
                Release(output);
            }
            IntPtr input = MediaType(PcmSubtype, AvgBytesPerSecond, SampleRate * Channels * 2);
            try
            {
                SetUInt32(input, BlockAlignment, Channels * 2);
                Check(Call(_mft, 15, 0, input, 0), "set PCM input type");
            }
            finally
            {
                Release(input);
            }
            OutputStreamInfo info;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, OutputStreamInfo*, int>)Slot(_mft, 7))(_mft, 0, &info), "output info");
            _outSize = (int)Math.Max(info.Size, 4096);
            _mftProvides = (info.Flags & ProvidesSamples) != 0;
            Message(NotifyBeginStreaming);
            Message(NotifyStartOfStream);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Whether this PC can encode AAC (the encoder is missing on "N" editions without the media pack).</summary>
    public static bool IsAvailable()
    {
        try
        {
            using var e = new MfAacEncoder();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IntPtr MediaType(Guid subtype, Guid avgBytesKey, int avgBytes)
    {
        Check(MFCreateMediaType(out IntPtr t), "media type");
        SetGuid(t, MajorType, AudioMajor);
        SetGuid(t, Subtype, subtype);
        SetUInt32(t, BitsPerSample, 16);
        SetUInt32(t, SamplesPerSecond, SampleRate);
        SetUInt32(t, NumChannels, Channels);
        SetUInt32(t, avgBytesKey, avgBytes);
        return t;
    }

    public void Encode(ReadOnlySpan<short> pcm, Action<byte[]> onFrame)
    {
        if (_mft == IntPtr.Zero || pcm.IsEmpty) return;
        int bytes = pcm.Length * 2;
        Check(MFCreateMemoryBuffer(bytes, out IntPtr buffer), "buffer");
        IntPtr sample = IntPtr.Zero;
        try
        {
            byte* data;
            int max, cur;
            Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int*, int*, int>)Slot(buffer, 3))(buffer, &data, &max, &cur), "lock");
            fixed (short* src = pcm) Buffer.MemoryCopy(src, data, max, bytes);
            ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(buffer, 4))(buffer);
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int, int>)Slot(buffer, 6))(buffer, bytes), "set length");

            Check(MFCreateSample(out sample), "sample");
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(sample, 42))(sample, buffer), "add buffer");
            long duration = pcm.Length / Channels * 10_000_000L / SampleRate;
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Slot(sample, 36))(sample, _time);
            ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)Slot(sample, 38))(sample, duration);
            _time += duration;

            Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(_mft, 24))(_mft, 0, sample, 0), "encode");
        }
        finally
        {
            Release(sample);
            Release(buffer);
        }
        Drain(onFrame);
    }

    private void Drain(Action<byte[]> onFrame)
    {
        while (true)
        {
            IntPtr sample = IntPtr.Zero, buffer = IntPtr.Zero;
            if (!_mftProvides)
            {
                Check(MFCreateSample(out sample), "sample");
                Check(MFCreateMemoryBuffer(_outSize, out buffer), "buffer");
                ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)Slot(sample, 42))(sample, buffer);
            }
            try
            {
                var odb = new OutputDataBuffer { Sample = sample };
                uint status;
                int hr = ((delegate* unmanaged[Stdcall]<IntPtr, uint, uint, OutputDataBuffer*, uint*, int>)Slot(_mft, 25))(_mft, 0, 1, &odb, &status);
                if (odb.Events != IntPtr.Zero) Release(odb.Events);
                if (_mftProvides) sample = odb.Sample;
                if (hr == NeedMoreInput) return;
                Check(hr, "encode output");

                IntPtr contiguous;
                Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)Slot(sample, 41))(sample, &contiguous), "output buffer");
                try
                {
                    byte* data;
                    int max, cur;
                    Check(((delegate* unmanaged[Stdcall]<IntPtr, byte**, int*, int*, int>)Slot(contiguous, 3))(contiguous, &data, &max, &cur), "lock");
                    try
                    {
                        if (cur > 0 && cur + 7 <= _frame.Length)
                        {
                            var frame = new byte[cur + 7];
                            HttpStreamServer.WriteAdtsHeader(frame, frame.Length, SampleRate, Channels);
                            new ReadOnlySpan<byte>(data, cur).CopyTo(frame.AsSpan(7));
                            onFrame(frame);
                        }
                    }
                    finally
                    {
                        ((delegate* unmanaged[Stdcall]<IntPtr, int>)Slot(contiguous, 4))(contiguous);
                    }
                }
                finally
                {
                    Release(contiguous);
                }
            }
            finally
            {
                Release(sample);
                Release(buffer);
            }
        }
    }

    private void Message(uint message) => Check(((delegate* unmanaged[Stdcall]<IntPtr, uint, nuint, int>)Slot(_mft, 23))(_mft, message, 0), "start encoder");

    private static IntPtr Slot(IntPtr obj, int index) => (*(IntPtr**)obj)[index];

    private static int Call(IntPtr obj, int index, uint stream, IntPtr type, uint flags) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, uint, int>)Slot(obj, index))(obj, stream, type, flags);

    private static void SetGuid(IntPtr attrs, Guid key, Guid value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, int>)Slot(attrs, 24))(attrs, &key, &value), "set attribute");

    private static void SetUInt32(IntPtr attrs, Guid key, int value) =>
        Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, uint, int>)Slot(attrs, 21))(attrs, &key, (uint)value), "set attribute");

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(obj, 2))(obj);
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new IOException($"AAC encoder: {what} failed (0x{hr:X8})");
    }

    public void Dispose()
    {
        IntPtr m = _mft;
        _mft = IntPtr.Zero;
        Release(m);
    }
}
