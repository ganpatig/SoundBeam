using System.Diagnostics;

namespace SoundBeam;

/// <summary>
/// Lets your other devices and your speakers reach this PC: one inbound rule for SoundBeam, local network only. Devices
/// send their messages to UDP 47810; speakers fetch the stream over HTTP and AirPlay speakers send timing requests.
/// </summary>
public static class Firewall
{
    const string RuleName = "SoundBeam (local network)";

    /// <summary>The rule is there and covers everything (versions before 0.8 made it for UDP 47810 only).</summary>
    public static bool RuleExists()
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo("netsh", $"advfirewall firewall show rule name=\"{RuleName}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 && !text.Contains("47810");
        }
        catch { return false; }
    }

    public static bool AddRule()
    {
        try
        {
            var exe = Environment.ProcessPath!;
            // One prompt: an older, narrower rule of the same name is replaced.
            var cmd = $"/c netsh advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1 & " +
                      $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=any remoteip=localsubnet program=\"{exe}\" profile=any";
            var p = Process.Start(new ProcessStartInfo("cmd.exe", cmd)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; } // user said No to the UAC prompt
    }
}
