using System.Runtime.InteropServices;
using static SoundBeam.CoreAudio;

namespace SoundBeam;

public enum OutputKind { Speakers, Headphones, Display }

/// <summary>One of Windows' own sound outputs: this PC's speakers, a monitor, wired or USB headphones.</summary>
public sealed record Output(string Id, string Name, OutputKind Kind, bool Default);

/// <summary>Windows' own outputs: which there are, which one is used, and their volume, as in Windows' sound settings.</summary>
public static class Outputs
{
    /// <summary>The outputs connected right now.</summary>
    public static List<Output> List()
    {
        var res = new List<Output>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        try
        {
            string? now = null;
            if (DefaultOutput(en) is { } d)
            {
                now = Id(d);
                ReleaseCom(d);
            }
            en.EnumAudioEndpoints(eRender, 1 /*active*/, out var all);
            all.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                all.Item(i, out var dev);
                try
                {
                    string id = Id(dev);
                    dev.OpenPropertyStore(0, out var props);
                    var kind = Props.GetUInt(props, Props.FormFactor) switch { 3 or 5 or 6 => OutputKind.Headphones, 9 => OutputKind.Display, _ => OutputKind.Speakers };
                    // "Speakers", "Headphones", or the monitor's name; the part Windows shows in front of the driver's name
                    string name = Props.GetString(props, Props.Description) ?? Props.GetString(props, Props.InterfaceFriendlyName) ?? "Sound output";
                    res.Add(new Output(id, name, kind, id == now));
                }
                catch (COMException) { } // it just left
                finally { ReleaseCom(dev); }
            }
            ReleaseCom(all);
        }
        finally { ReleaseCom(en); }
        return res;
    }

    /// <summary>Makes an output the one everything plays on, the way Windows' own volume pop-up does.</summary>
    public static void MakeDefault(string id)
    {
        var p = (IPolicyConfig)new PolicyConfigCom();
        try { for (int role = 0; role < 3; role++) Marshal.ThrowExceptionForHR(p.SetDefaultEndpoint(id, role)); }
        finally { ReleaseCom(p); }
    }

    static T With<T>(string id, Func<IAudioEndpointVolume, T> f, T fail)
    {
        IMMDeviceEnumerator? en = null;
        IMMDevice? dev = null;
        IAudioEndpointVolume? v = null;
        try
        {
            en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
            en.GetDevice(id, out dev);
            v = Activate<IAudioEndpointVolume>(dev);
            return f(v);
        }
        catch (COMException) { return fail; }
        finally
        {
            ReleaseCom(v);
            ReleaseCom(dev);
            ReleaseCom(en);
        }
    }

    public static int? Volume(string id) => With<int?>(id, v =>
    {
        v.GetMasterVolumeLevelScalar(out float level);
        v.GetMute(out bool muted);
        return muted ? 0 : (int)Math.Round(level * 100);
    }, null);

    public static void SetVolume(string id, int volume) => With(id, v =>
    {
        var none = Guid.Empty;
        v.SetMasterVolumeLevelScalar(volume / 100f, ref none);
        v.SetMute(volume == 0, ref none);
        return true;
    }, false);

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")] class PolicyConfigCom { }

    /// <summary>Windows' own, not documented but the same since Windows 7; sound settings and every output switcher use it.</summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        void GetMixFormat(); void GetDeviceFormat(); void ResetDeviceFormat(); void SetDeviceFormat(); void GetProcessingPeriod();
        void SetProcessingPeriod(); void GetShareMode(); void SetShareMode(); void GetPropertyValue(); void SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }
}
