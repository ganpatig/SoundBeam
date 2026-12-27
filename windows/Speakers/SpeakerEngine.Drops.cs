using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using SoundBeam.Speakers.Audio;
using SoundBeam.Speakers.Discovery;
using SoundBeam.Speakers.Streaming;

namespace SoundBeam.Speakers;

/// <summary>Speakers that connect, drop out, come back, or don't.</summary>
public sealed partial class SpeakerEngine
{
    void OnOutputState(NetOutput o)
    {
        Speaker? ended = null, dropped = null;
        string? failed = null;
        double droppedAt = 0;
        lock (gate)
        {
            var x = live.Values.FirstOrDefault(v => ReferenceEquals(v.Output, o));
            if (x == null) return; // an output that was replaced or stopped
            double now = Now;
            switch (o.State)
            {
                case OutputState.Connecting when !x.Attempting:
                    x.State = SpeakerState.Connecting;
                    break;
                case OutputState.WaitingForPin:
                    x.State = SpeakerState.NeedsPin;
                    x.Problem = "Type the code the speaker shows";
                    break;
                case OutputState.Playing:
                    if (x.Attempting) Log.Write($"speakers: {x.Device.Name} is back");
                    x.Attempting = false;
                    x.Attempts = 0;
                    if (x.State != SpeakerState.Playing)
                    {
                        NoteOurUri(x, o);
                        if (double.IsPositiveInfinity(x.AudibleAt)) x.AudibleAt = now + o.StartsAfter;
                    }
                    x.State = SpeakerState.Playing;
                    x.Problem = null;
                    x.UpSince = now;
                    x.DownSince = double.NaN;
                    break;
                case OutputState.Failed when o.EndedBySpeaker:
                    // Stopped on the speaker or taken over by another app: that's someone's choice, so no reconnecting
                    x.Problem = o.Problem ?? "stopped on the speaker";
                    Drop(x.Id);
                    ended = x;
                    break;
                case OutputState.Failed when x.Attempting:
                    // One reconnect attempt failed
                    x.Attempting = false;
                    x.Output = null;
                    session?.Remove(x.Id);
                    if (pinRefused.Remove(x.Device.Id))
                        Fail(x, "It needs pairing again. Choose it again to type its code.");
                    else x.NextAt = now + RetryDelays[Math.Min(x.Attempts - 1, RetryDelays.Length - 1)];
                    break;
                case OutputState.Failed when x.State == SpeakerState.Playing:
                    Lost(x, o.Problem ?? "the speaker stopped answering", now);
                    if (x.State == SpeakerState.Reconnecting && !x.Network)
                    {
                        dropped = x;
                        droppedAt = x.DownSince;
                        x.NextAt = now + Math.Max(RetryDelays[0], 2.5); // after the check for a take-over
                    }
                    break;
                case OutputState.Failed:
                    failed = Fail(x, "Couldn't play: " + (o.Problem ?? "it didn't connect"));
                    break;
            }
        }
        if (failed != null) StopIfIdle();
        if (ended != null) AfterEnded(NameFor(ended.Id), ended.Problem ?? "stopped");
        if (dropped != null) CheckTakenOver(dropped, droppedAt);
        UpdateQuiet();
        Raise();
        Tick();
    }

    /// <summary>A playing speaker stopped answering (lock held).</summary>
    void Lost(Speaker x, string reason, double now)
    {
        bool offline = !Reachable(x.Device.Host);
        bool stable = !double.IsNaN(x.UpSince) && now - x.UpSince >= Stable;
        x.Output = null;
        session?.Remove(x.Id);
        if (!stable && !offline)
        {
            // Dropped straight after connecting: a real problem, not a drop-out
            Fail(x, "Couldn't play: " + reason);
            return;
        }
        x.State = SpeakerState.Reconnecting;
        x.Problem = offline ? "Wi-Fi lost" : reason;
        x.Network = offline;
        x.DownSince = now;
        x.NextAt = now + (offline ? WaitForNetwork : RetryDelays[0]);
        Log.Write($"speakers: lost {x.Device.Name} ({x.Problem}), reconnecting");
    }

    /// <summary>
    /// It doesn't play and won't be tried again until it's chosen again (lock held). What it was to replace plays on;
    /// if nothing else plays, the sound is still on this PC, because this PC only goes quiet for a speaker that plays.
    /// </summary>
    string Fail(Speaker x, string why)
    {
        Log.Write($"speakers: {NameFor(x.Id)}: {why}");
        problems[x.Id] = (why, Now);
        Drop(x.Id);
        if (chosen.Count == 0) Notice = $"{NameFor(x.Id)}: {why}";
        return x.Id;
    }

    /// <summary>Every half second while playing, and after every change: reconnects, and looks after the music.</summary>
    void Tick()
    {
        string? stop = null;
        lock (gate)
        {
            if (session == null) return;
            double now = Now;
            bool anyUp = live.Values.Any(v => v.State == SpeakerState.Playing);
            foreach (var x in live.Values.ToList())
            {
                if (x.State != SpeakerState.Reconnecting || x.Attempting) continue;
                if (anyUp && now - x.DownSince >= GiveUp)
                {
                    // The other speakers still play: let this one go, as an iPhone does
                    Fail(x, "Out of reach for 5 minutes");
                    continue;
                }
                if (now >= x.NextAt) Attempt(x, now);
            }
            int speakers = live.Values.Count(v => v.State is SpeakerState.Playing or SpeakerState.Reconnecting);
            int down = live.Values.Count(v => v.State == SpeakerState.Reconnecting);
            bool wifi = live.Values.Any(v => v.State == SpeakerState.Reconnecting && v.Network);
            switch (hold.Update(now, speakers, down))
            {
                case MusicHold.Action.Pause:
                    pauser.Pause();
                    Notice = wifi ? "Wi-Fi lost. Your music is paused until your speakers are back."
                        : "Your speakers stopped answering. Your music is paused until they're back.";
                    break;
                case MusicHold.Action.Resume:
                    pauser.Resume();
                    Notice = "Reconnected. Your music carries on.";
                    break;
                case MusicHold.Action.KeepPaused:
                    pauser.Forget();
                    break;
                case MusicHold.Action.Back:
                    Notice = "Your speakers are back. Press play to continue.";
                    break;
                case MusicHold.Action.Stop:
                    pauser.Forget();
                    stop = "SoundBeam stopped: your speakers were out of reach for 5 minutes";
                    break;
            }
            // AirPlay's progress bar: the position again every 10 s
            if (now - lastSongPush >= 10 && songs?.Song is { Playing: true } song)
            {
                lastSongPush = now;
                session.SetSong(song);
            }
        }
        if (stop != null) Stop(stop);
    }

    /// <summary>One reconnect attempt (lock held).</summary>
    void Attempt(Speaker x, double now)
    {
        // A rescan may have found the speaker at a new address
        var dev = groups.FirstOrDefault(g => g.Id == x.Id)?.Options.FirstOrDefault(o => o.Id == x.Device.Id) ?? x.Device;
        if (!Reachable(dev.Host))
        {
            // No network to reach it on: try again later
            x.NextAt = now + WaitForNetwork;
            return;
        }
        x.Device = dev;
        x.Attempting = true;
        x.Attempts++;
        Connect(x);
    }

    /// <summary>Network addresses changed (Wi-Fi lost or back, another network).</summary>
    void OnNetworkChanged(object? sender, EventArgs e)
    {
        bool rescan = false;
        lock (gate)
        {
            if (session == null) return;
            double now = Now;
            foreach (var x in live.Values.ToList())
            {
                bool reach = Reachable(x.Device.Host);
                if (!reach && x.State is SpeakerState.Playing or SpeakerState.Connecting)
                {
                    // Every speaker on the lost network is gone now, not when its connection times out
                    x.UpSince = now - Stable;
                    Lost(x, "Wi-Fi lost", now);
                }
                else if (reach && x.State == SpeakerState.Reconnecting)
                {
                    // Back: reconnect now instead of at the next retry
                    x.Attempts = 0;
                    x.NextAt = now;
                    rescan = true;
                }
            }
            // A restarted router may have given the speakers new addresses
            if (rescan && now - lastRescan > 30) lastRescan = now;
            else rescan = false;
        }
        if (rescan) _ = Search();
        Raise();
        Tick();
    }

    /// <summary>This PC has a network path to <paramref name="host"/> right now (names and unknown forms: assume yes).</summary>
    static bool Reachable(string host)
    {
        if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip)) return true;
        uint h = Be(ip);
        var nets = LocalNetwork.Subnets();
        return nets.Count == 0 || nets.Any(n => (Be(n.Address) & Be(n.Mask)) == (h & Be(n.Mask)));
    }

    static uint Be(IPAddress a)
    {
        byte[] b = a.GetAddressBytes();
        return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]);
    }

    // ------------------------------------------------------------------------------------------ song info

    void OnSong(NowPlaying song)
    {
        NetworkSession? n;
        lock (gate)
        {
            n = session;
            lastSongPush = Now;
        }
        n?.SetSong(song);
    }
}
