using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json.Nodes;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;

namespace SoundBeam;

/// <summary>
/// Handoff messages as Bluetooth advertisements (see <see cref="Proto"/>), for when two devices share no Wi-Fi: no
/// connection to set up, so nothing to fail. On air only for the few seconds of a handoff, and listening only while
/// that could lead somewhere: this PC has headphones another device may want, or it's asking for them.
/// </summary>
public sealed class Beacons(string selfId) : IDisposable
{
    /// <summary>How long a message stays on air after it was last sent: phones listen for a second every four.</summary>
    static readonly TimeSpan OnAir = TimeSpan.FromSeconds(5);

    readonly object gate = new();
    readonly List<(string Key, byte[] Payload, DateTime Until)> messages = new();
    BluetoothLEAdvertisementWatcher? watcher, headsets;
    BluetoothLEAdvertisementPublisher? publisher;
    byte[]? advertised;
    System.Threading.Timer? next, restart;
    ushort number = (ushort)Random.Shared.Next(0x10000);
    Proto.Keys? keys;
    bool listening, supported = true;
    ulong[] addresses = [];

    /// <summary>An advertisement in SoundBeam's form was heard: not yet known whose.</summary>
    public event Action<byte[]>? Heard;
    /// <summary>One of <see cref="Addresses"/> was heard: headphones that just came out of their case.</summary>
    public event Action<ulong>? AddressHeard;

    public void Use(Proto.Keys? k)
    {
        lock (gate)
        {
            keys = k;
            messages.Clear();
        }
        Show();
    }

    public void Listen(bool on)
    {
        lock (gate)
        {
            if (on == listening) return;
            listening = on;
        }
        Log.Write(on ? "bluetooth: listening" : "bluetooth: not listening");
        Task.Run(Watch);
    }

    void Watch()
    {
        lock (gate)
        {
            bool want = listening && supported;
            if (want == (watcher != null)) return;
            if (!want)
            {
                Stop(ref watcher);
                return;
            }
            try
            {
                // Only this kind of advertisement wakes SoundBeam. Passive: nothing is asked back.
                var f = new BluetoothLEAdvertisementFilter();
                f.BytePatterns.Add(new BluetoothLEAdvertisementBytePattern(0xFF, 0, new byte[] { 0xFF, 0xFF }.AsBuffer()));
                var w = new BluetoothLEAdvertisementWatcher(f) { ScanningMode = BluetoothLEScanningMode.Passive };
                w.Received += (_, e) =>
                {
                    foreach (var d in e.Advertisement.ManufacturerData)
                        if (d.CompanyId == Proto.Company && d.Data.Length == Proto.BeaconSize) Heard?.Invoke(d.Data.ToArray());
                };
                w.Stopped += OnStopped;
                w.Start();
                watcher = w;
            }
            catch (Exception e)
            {
                Log.Write("bluetooth: can't listen: " + e.Message);
                supported = e is not PlatformNotSupportedException;
            }
        }
    }

    /// <summary>Windows ends it when Bluetooth is switched off or the PC sleeps: try again later.</summary>
    void OnStopped(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
    {
        lock (gate)
        {
            if (w != watcher) return;
            watcher = null;
            restart ??= new System.Threading.Timer(_ => Watch());
            restart.Change(TimeSpan.FromSeconds(20), Timeout.InfiniteTimeSpan);
        }
    }

    static void Stop(ref BluetoothLEAdvertisementWatcher? w)
    {
        var x = w;
        w = null;
        try { x?.Stop(); } catch { }
    }

    /// <summary>Bluetooth addresses to report when heard: our headphones, while nobody has them and sound plays here.</summary>
    public ulong[] Addresses
    {
        get => addresses;
        set
        {
            lock (gate)
            {
                if (value.SequenceEqual(addresses)) return;
                addresses = value;
                if (value.Length == 0) Stop(ref headsets);
                else if (headsets == null) try
                {
                    var w = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                    w.Received += (_, e) => { if (Array.IndexOf(addresses, e.BluetoothAddress) >= 0) AddressHeard?.Invoke(e.BluetoothAddress); };
                    w.Start();
                    headsets = w;
                }
                catch (Exception e) { Log.Write("bluetooth: " + e.Message); }
            }
        }
    }

    static string KeyOf(JsonObject m) => $"{(string?)m["type"]}:{(string?)m["id"] ?? (string?)m["h"]}";

    /// <summary>On air at once; a repeat of the same request just keeps it there.</summary>
    public void Say(JsonObject m)
    {
        lock (gate)
        {
            if (keys == null || Proto.Beacon(keys, selfId, ++number, m, DateTimeOffset.UtcNow) is not { } b) return;
            string key = KeyOf(m);
            messages.RemoveAll(x => x.Key == key || x.Until <= DateTime.UtcNow);
            messages.Add((key, b, DateTime.UtcNow + OnAir));
        }
        Show();
    }

    /// <summary>Puts the newest message on air, or nothing.</summary>
    void Show() => Task.Run(() =>
    {
        lock (gate)
        {
            messages.RemoveAll(x => x.Until <= DateTime.UtcNow);
            byte[]? want = messages.Count > 0 ? messages[^1].Payload : null;
            if (messages.Count > 0)
            {
                next ??= new System.Threading.Timer(_ => Show());
                next.Change(messages[^1].Until - DateTime.UtcNow + TimeSpan.FromMilliseconds(50) is { Ticks: > 0 } t ? t : TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan);
            }
            if (want == advertised) return;
            // Windows can't change a running advertisement: replace it
            try { publisher?.Stop(); } catch { }
            publisher = null;
            advertised = want;
            if (want == null) return;
            try
            {
                var adv = new BluetoothLEAdvertisement();
                adv.ManufacturerData.Add(new BluetoothLEManufacturerData(Proto.Company, want.AsBuffer()));
                publisher = new BluetoothLEAdvertisementPublisher(adv);
                publisher.Start();
            }
            catch (Exception e) { Log.Write("bluetooth: can't announce: " + e.Message); }
        }
    });

    public void Dispose()
    {
        lock (gate)
        {
            listening = false;
            messages.Clear();
            next?.Dispose();
            restart?.Dispose();
            Stop(ref watcher);
            Stop(ref headsets);
            try { publisher?.Stop(); } catch { }
            publisher = null;
        }
    }
}
