using System.Diagnostics;

namespace SoundBeam;

/// <summary>
/// Lets your other devices and your speakers reach this PC: one inbound rule for SoundBeam, local network only. Devices
/// send their messages to UDP 47810; speakers fetch the stream over HTTP and AirPlay speakers send timing requests.
/// </summary>
public static class Firewall
{
    const string RuleName = "SoundBeam (local network)";

    /// <summary>By full path: the command that adds the rule runs as administrator, so nothing else may answer to the name.</summary>
    static string System32(string program) => System.IO.Path.Combine(Environment.SystemDirectory, program);
    static readonly string Netsh = System32("netsh.exe");

    const int Udp = 17, Tcp = 6, Any = 256;

    /// <summary>A rule for what comes in to SoundBeam. Profiles: 1 at work, 2 private, 4 public networks.</summary>
    internal sealed record Rule(bool Allow, int Profiles, int Protocol, string? Ports);

    /// <summary>Whether Windows lets your devices and speakers reach SoundBeam, on the kind of network this PC is on now. Takes about half a second.</summary>
    public static bool LetsIn()
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2")!)!;
            int now = policy.CurrentProfileTypes;
            var kinds = new[] { 1, 2, 4 }.Where(k => (now & k) != 0).ToList();
            foreach (int k in kinds)
                if (!(bool)policy.FirewallEnabled[k]) return true; // off, or another firewall does its work
            string exe = Environment.ProcessPath!;
            var rules = new List<Rule>();
            foreach (dynamic r in policy.Rules)
                if ((string?)r.ApplicationName is { } program && string.Equals(Environment.ExpandEnvironmentVariables(program), exe, StringComparison.OrdinalIgnoreCase) && (bool)r.Enabled && (int)r.Direction == 1)
                    rules.Add(new Rule((int)r.Action == 1, (int)r.Profiles, (int)r.Protocol, (string?)r.LocalPorts));
            return kinds.Count == 0 || kinds.Any(k => LetsIn(k, rules));
        }
        catch (Exception e)
        {
            Log.Write("firewall: " + e.Message);
            return true; // nothing to ask for when it can't be told
        }
    }

    /// <summary>
    /// A rule that blocks wins over all that allow. Windows makes one when its own question about SoundBeam is closed
    /// without an answer, so finding SoundBeam's own rule isn't enough.
    /// </summary>
    internal static bool LetsIn(int profile, IReadOnlyCollection<Rule> rules) => new[] { Udp, Tcp }.All(protocol =>
    {
        var here = rules.Where(r => (r.Profiles & profile) != 0 && (r.Protocol == protocol || r.Protocol == Any)).ToList();
        return here.All(r => r.Allow) && here.Any(r => r.Ports is null or "" or "*" || protocol == Udp && r.Ports.Split(',').Contains("47810"));
    });

    public static bool AddRule()
    {
        try
        {
            var exe = Environment.ProcessPath!;
            // One prompt. What was there for SoundBeam goes first: an older rule of the same name, and those Windows made that block it.
            var cmd = $"/d /c {Netsh} advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1 & " +
                      $"{Netsh} advfirewall firewall delete rule name=all dir=in program=\"{exe}\" >nul 2>&1 & " +
                      $"{Netsh} advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow protocol=any remoteip=localsubnet program=\"{exe}\" profile=any";
            var p = Process.Start(new ProcessStartInfo(System32("cmd.exe"), cmd)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch { return false; } // user said No to the UAC prompt
    }
}
