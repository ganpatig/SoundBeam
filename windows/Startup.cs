using Microsoft.Win32;

namespace SoundBeam;

public static class AutoStart
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Enabled
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue("SoundBeam") != null; }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key);
            if (value) k.SetValue("SoundBeam", $"\"{Environment.ProcessPath}\" --tray");
            else k.DeleteValue("SoundBeam", false);
        }
    }

    /// <summary>Takes another app (BlueHop, which SoundBeam replaced) out of the programs started with Windows.</summary>
    public static void Remove(string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(Key, writable: true);
        k?.DeleteValue(name, false);
    }
}
