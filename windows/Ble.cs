using System.Collections.Concurrent;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;

namespace SoundBeam;

/// <summary>
/// Bluetooth LE path between your own devices, for when they share no network (the way Apple devices hand off AirPods).
/// Each device advertises the SoundBeam service with 8 bytes of service data:
///   group tag = HMAC-SHA256(pair key, "bluehop-ble")[0..4]  (only devices with your pair code recognise it)
///   device    = SHA-256(device id)[0..4]
/// and runs a GATT server with one writable characteristic. Messages are written to the other device's
/// characteristic in chunks of [msgId u16 LE][index][count] + up to 180 bytes.
/// </summary>
public sealed class Ble : IDisposable
{
    public static readonly Guid ServiceUuid = new("6b1e0f2a-8d4c-4b6e-9a51-3f2c7d9e4b10");
    public static readonly Guid MessageUuid = new("6b1e0f2b-8d4c-4b6e-9a51-3f2c7d9e4b10");
    const int ChunkData = 180;

    readonly string selfId;
    readonly byte[] selfHash;
    readonly Action<string> deliver;
    byte[] tag = new byte[4];
    bool enabled;
    GattServiceProvider? provider;
    // Two filtered listeners (the Bluetooth stack only hands us SoundBeam adverts, not every advert nearby) and, only
    // while we're waiting for free headphones to show up, one that sees everything (headphone adverts can't be matched
    // by content, only by address).
    BluetoothLEAdvertisementWatcher? watcher, watcherSvc, watcherAll;
    /// <summary>What this PC's Bluetooth can do, as found at start (shown on the Headphones page).</summary>
    public string Capabilities { get; private set; } = "";
    public bool CanAdvertise { get; private set; }
    BluetoothLEAdvertisementPublisher? publisher;
    readonly ConcurrentDictionary<string, (ulong addr, BluetoothAddressType type, DateTime seen)> nearby = new();
    readonly ConcurrentDictionary<ulong, DateTime> failedUntil = new();
    readonly ConcurrentDictionary<ulong, DateTime> lastUse = new();
    readonly ConcurrentDictionary<ulong, GattCharacteristic> links = new();
    readonly ConcurrentDictionary<ulong, SemaphoreSlim> locks = new();
    readonly ConcurrentDictionary<string, byte[]?[]> partial = new();
    int msgId;
    readonly SemaphoreSlim startGate = new(1, 1);

    public string State { get; private set; } = "Off";
    public event Action? StateChanged;
    /// <summary>A SoundBeam beacon (24 bytes, our group tag) was heard.</summary>
    public event Action<byte[]>? BeaconHeard;
    BluetoothLEAdvertisementWatcher NewWatcher(byte type, byte[] prefix)
    {
        var f = new BluetoothLEAdvertisementFilter();
        f.BytePatterns.Add(new BluetoothLEAdvertisementBytePattern(type, 0, prefix.AsBuffer()));
        var w = new BluetoothLEAdvertisementWatcher(f) { ScanningMode = BluetoothLEScanningMode.Passive };
        w.Received += OnAdvertisement;
        w.Stopped += OnWatcherStopped;
        return w;
    }

    ulong[] watchAddrs = [];
    /// <summary>Bluetooth addresses to report when heard (our headphones, while nobody has them and sound plays here).</summary>
    public ulong[] WatchAddrs
    {
        get => watchAddrs;
        set { if (value.SequenceEqual(watchAddrs)) return; watchAddrs = value; UpdateWatchAll(); }
    }

    void UpdateWatchAll()
    {
        try
        {
            bool want = enabled && watcher != null && watchAddrs.Length > 0;
            if (want && watcherAll == null)
            {
                watcherAll = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Passive };
                watcherAll.Received += (w, e) => { var a = watchAddrs; if (Array.IndexOf(a, e.BluetoothAddress) >= 0) AddressHeard?.Invoke(e.BluetoothAddress); };
                watcherAll.Start();
            }
            else if (!want && watcherAll != null) { try { watcherAll.Stop(); } catch { } watcherAll = null; }
        }
        catch (Exception e) { Log.Write("ble watch: " + e.Message); }
    }
    public event Action<ulong>? AddressHeard;

    // ---- beacon (connectionless) ----
    byte[] key = new byte[32];
    ushort beaconSeq = (ushort)Random.Shared.Next(0x10000);
    /// <summary>Bytes 10-20 of our state beacon (what it says), to tell a real change from the same state again.</summary>
    byte[]? stateBody;
    byte[]? statePayload;
    readonly object beaconLock = new();
    // Handoff messages on air, newest last. A new message goes on air at once (it doesn't wait behind older ones);
    // each stays up to 5 s after it was last sent, and a repeat (same request) just keeps its beacon on air.
    readonly List<(string key, JsonObject m, DateTime until)> messages = new();
    (string key, byte[] payload)? showing;
    byte[]? advertised;
    System.Threading.Timer? beaconTimer;
    /// <summary>How long a message beacon stays on air after it was last sent: phones scan in ~1 s windows every ~4 s.</summary>
    static readonly TimeSpan HoldMessage = TimeSpan.FromSeconds(5);

    public Ble(string selfId, Action<string> deliver)
    {
        this.selfId = selfId;
        this.deliver = deliver;
        selfHash = HashOf(selfId);
    }

    public static byte[] HashOf(string id) => SHA256.HashData(Encoding.UTF8.GetBytes(id))[..4];
    public static byte[] TagFor(string code) => HMACSHA256.HashData(Net.KeyFor(code), Encoding.UTF8.GetBytes("bluehop-ble"))[..4];

    void SetState(string st) { if (st != State) { State = st; Log.Write("bluetooth link: " + st); StateChanged?.Invoke(); } }

    public void Configure(bool on, string code)
    {
        enabled = on;
        tag = TagFor(code);
        key = Net.KeyFor(code);
        lock (beaconLock) { statePayload = null; stateBody = null; messages.Clear(); showing = null; advertised = null; }
        nearby.Clear();
        _ = Restart();
    }

    async Task Restart()
    {
        await startGate.WaitAsync();
        try
        {
            Stop();
            if (!enabled) { SetState("Off"); return; }
            var adapter = await BluetoothAdapter.GetDefaultAsync();
            if (adapter == null || !adapter.IsLowEnergySupported) { SetState("Not supported"); return; }

            CanAdvertise = adapter.IsPeripheralRoleSupported;
            Capabilities = $"Bluetooth LE ✓ · listen {(adapter.IsCentralRoleSupported ? "✓" : "✗")} · announce {(adapter.IsPeripheralRoleSupported ? "✓" : "✗")} · announce offload {(adapter.IsAdvertisementOffloadSupported ? "✓" : "✗")}";
            Log.Write("bluetooth: " + Capabilities);
            // Passive: our data is in the advert itself, no scan requests needed. Filtered by content in the stack.
            watcher = NewWatcher(0xFF, [0xFF, 0xFF, .. tag]);                                   // beacons (company 0xFFFF + tag)
            watcherSvc = NewWatcher(0x21, [.. ServiceUuid.ToByteArray(bigEndian: true).Reverse(), .. tag]); // service data
            watcher.Start();
            watcherSvc.Start();
            UpdateWatchAll();

            if (!adapter.IsPeripheralRoleSupported) { SetState("Send only"); return; }
            var res = await GattServiceProvider.CreateAsync(ServiceUuid);
            if (res.Error != BluetoothError.Success) { SetState("Send only"); Log.Write($"gatt: {res.Error}"); return; }
            provider = res.ServiceProvider;
            var ch = await provider.Service.CreateCharacteristicAsync(MessageUuid, new GattLocalCharacteristicParameters
            {
                CharacteristicProperties = GattCharacteristicProperties.Write | GattCharacteristicProperties.WriteWithoutResponse,
                WriteProtectionLevel = GattProtectionLevel.Plain,
            });
            ch.Characteristic.WriteRequested += OnWrite;
            // The GATT server's own advertisement (for the connection-based link). Flags + 128-bit UUID + service data
            // overflow 31 bytes, so the service data rides in the scan response; the beacon below also says who we are,
            // and phones try every address they heard for this PC.
            byte[] sd0 = [.. tag, .. selfHash];
            provider.StartAdvertising(new GattServiceProviderAdvertisingParameters { IsConnectable = true, IsDiscoverable = true, ServiceData = sd0.AsBuffer() });
            // No fixed timer: the beacon changes when the state or a message does, and the timer only wakes us when the
            // message on air is due to go (or to try again after Windows dropped the advertisement).
            beaconTimer ??= new System.Threading.Timer(_ => BeaconTick());
            SetState("On");
            BeaconTick();
        }
        catch (Exception e) { Log.Write("ble: " + e.Message); SetState("Bluetooth is off"); }
        finally { startGate.Release(); }
    }

    void Stop()
    {
        try { watcher?.Stop(); } catch { }
        try { watcherSvc?.Stop(); } catch { }
        try { watcherAll?.Stop(); } catch { }
        watcher = watcherSvc = watcherAll = null;
        try { provider?.StopAdvertising(); } catch { }
        provider = null;
        try { publisher?.Stop(); } catch { }
        publisher = null;
        advertised = null;
        foreach (var l in links.Values) try { l.Service.Device.Dispose(); } catch { }
        links.Clear();
    }

    /// <summary>Our current state (from the hello message); goes on air whenever no message beacon is showing.</summary>
    public void SetBeaconState(JsonObject hello)
    {
        if (!enabled) return;
        lock (beaconLock)
        {
            // Same content: keep the same beacon (receivers drop repeats by seq).
            if (Beacon.Encode(key, tag, selfId, 0, hello) is not { } probe) return;
            var body = probe[10..20];
            if (statePayload != null && stateBody != null && body.AsSpan().SequenceEqual(stateBody)) return;
            stateBody = body;
            statePayload = Beacon.Encode(key, tag, selfId, ++beaconSeq, hello);
        }
        BeaconTick();
    }

    static string KeyOf(JsonObject m) => $"{(string?)m["type"]}:{(string?)m["id"] ?? (string?)m["h"]}";

    /// <summary>A handoff message: on air at once and for 5 s; then any older one still due, then our state again.</summary>
    public void QueueBeacon(JsonObject m)
    {
        if (!enabled) return;
        lock (beaconLock)
        {
            var k = KeyOf(m);
            var now = DateTime.UtcNow;
            messages.RemoveAll(x => x.key == k || x.until <= now);
            messages.Add((k, m, now + HoldMessage));
            if (messages.Count > 8) messages.RemoveAt(0);
        }
        BeaconTick();
    }

    readonly object tickLock = new();
    /// <summary>Puts the right beacon on air. Runs when the state or a message changes, and from the timer; one at a time,
    /// so two callers never both replace the advertisement.</summary>
    void BeaconTick() { lock (tickLock) BeaconTickNow(); }

    void BeaconTickNow()
    {
        try
        {
            if (!enabled || State != "On") return;
            byte[]? want;
            lock (beaconLock)
            {
                var now = DateTime.UtcNow;
                messages.RemoveAll(x => x.until <= now);
                want = null;
                // The newest message still due; a message that can't go in a beacon is dropped.
                while (want == null && messages.Count > 0)
                {
                    var (k, m, _) = messages[^1];
                    if (showing is { } sh && sh.key == k) want = sh.payload;
                    else if (Beacon.Encode(key, tag, selfId, ++beaconSeq, m) is { } p) { showing = (k, p); want = p; }
                    else messages.RemoveAt(messages.Count - 1);
                }
                if (want == null) { showing = null; want = statePayload; }
                // Come back when the message on air is due to go (the newest one goes last).
                if (messages.Count > 0) beaconTimer?.Change((long)Math.Max(1, (messages[^1].until - now).TotalMilliseconds + 50), Timeout.Infinite);
                if (want == null || (advertised != null && want.SequenceEqual(advertised))) return;
                advertised = want;
            }
            // Windows can't change a running advertisement: replace it.
            try { publisher?.Stop(); } catch { }
            var adv = new BluetoothLEAdvertisement();
            adv.ManufacturerData.Add(new BluetoothLEManufacturerData(Beacon.Company, want.AsBuffer()));
            var pub = new BluetoothLEAdvertisementPublisher(adv);
            pub.StatusChanged += (p, e) =>
            {
                if (e.Status == BluetoothLEAdvertisementPublisherStatus.Aborted) { Log.Write($"ble beacon: {e.Error}"); lock (beaconLock) advertised = null; RetryBeacon(); }
            };
            pub.Start();
            publisher = pub;
        }
        catch (Exception e) { Log.Write("ble beacon: " + e.Message); lock (beaconLock) advertised = null; RetryBeacon(); }
    }

    /// <summary>Windows dropped or refused the beacon: put it on air again in a few seconds.</summary>
    void RetryBeacon() { try { beaconTimer?.Change(5000, Timeout.Infinite); } catch (ObjectDisposedException) { } }

    void OnAdvertisement(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementReceivedEventArgs e)
    {
        foreach (var md in e.Advertisement.ManufacturerData)
        {
            if (md.CompanyId != Beacon.Company || md.Data.Length != Beacon.Size) continue;
            var b = md.Data.ToArray();
            if (b.AsSpan(0, 4).SequenceEqual(tag)) BeaconHeard?.Invoke(b);
        }
        foreach (var sec in e.Advertisement.DataSections)
        {
            if (sec.DataType != 0x21 || sec.Data.Length < 16 + 8) continue; // service data, 128-bit UUID
            var d = sec.Data.ToArray();
            // UUIDs are little-endian in advertisements.
            var uuid = d[..16].Reverse().ToArray();
            if (!uuid.SequenceEqual(ServiceUuid.ToByteArray(bigEndian: true))) continue;
            if (!d.AsSpan(16, 4).SequenceEqual(tag)) continue;           // someone else's SoundBeam
            var dev = Convert.ToHexString(d, 20, 4);
            if (dev == Convert.ToHexString(selfHash)) continue;
            if (!nearby.TryGetValue(dev, out var old) || DateTime.UtcNow - old.seen > TimeSpan.FromSeconds(30) || old.addr != e.BluetoothAddress)
                Log.Write($"ble: heard device {dev} ({e.BluetoothAddressType}, {e.RawSignalStrengthInDBm} dBm)");
            nearby[dev] = (e.BluetoothAddress, e.BluetoothAddressType, DateTime.UtcNow);
        }
    }

    void OnWatcherStopped(BluetoothLEAdvertisementWatcher w, BluetoothLEAdvertisementWatcherStoppedEventArgs e)
    {
        // Windows stops the scan when Bluetooth is switched off or the radio is busy: start again.
        if (!enabled || (w != watcher && w != watcherSvc)) return;
        Log.Write($"ble scan stopped: {e.Error}");
        _ = Task.Delay(5000).ContinueWith(_ => { if (enabled && w == watcher) _ = Restart(); });
    }

    IEnumerable<(ulong addr, BluetoothAddressType type)> Fresh() =>
        nearby.Values.Where(v => DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30)).Select(v => (v.addr, v.type));

    /// <summary>True if this device's SoundBeam advertisement was heard recently.</summary>
    public bool IsNearby(string peerId) =>
        nearby.TryGetValue(Convert.ToHexString(HashOf(peerId)), out var v) && DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30);

    public void SendAll(string packet)
    {
        // Let go of links nobody used for a while (e.g. a phone that moved to a new private address).
        foreach (var a in links.Keys)
            if (!lastUse.TryGetValue(a, out var t) || DateTime.UtcNow - t > TimeSpan.FromSeconds(90)) Drop(a);
        foreach (var (a, t) in Fresh()) _ = Write(a, t, packet);
    }

    public void Send(string peerId, string packet)
    {
        if (nearby.TryGetValue(Convert.ToHexString(HashOf(peerId)), out var v) && DateTime.UtcNow - v.seen < TimeSpan.FromSeconds(30))
            _ = Write(v.addr, v.type, packet);
    }

    async Task Write(ulong addr, BluetoothAddressType type, string packet)
    {
        if (!enabled) return;
        // A device that just failed to connect is skipped for a while (the message still goes by Wi-Fi / internet),
        // so failing connects don't pile up behind each other.
        if (failedUntil.TryGetValue(addr, out var until) && DateTime.UtcNow < until) return;
        var queued = DateTime.UtcNow;
        var gate = locks.GetOrAdd(addr, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                // Messages are only worth sending while fresh (they expire after 2 minutes anyway, hellos repeat).
                if (DateTime.UtcNow - queued > TimeSpan.FromSeconds(8)) return;
                if (await WriteOnce(addr, type, packet)) { failedUntil.TryRemove(addr, out _); return; }
                Drop(addr);
            }
            failedUntil[addr] = DateTime.UtcNow.AddSeconds(10);
        }
        finally { gate.Release(); }
    }

    async Task<bool> WriteOnce(ulong addr, BluetoothAddressType type, string packet)
    {
        var data = Encoding.UTF8.GetBytes(packet);
        var id = (ushort)Interlocked.Increment(ref msgId);
        try
        {
            var ch = await Link(addr, type);
            if (ch == null) return false;
            // Each chunk must fit one ATT packet (no long writes): MTU - 3 bytes ATT header - 4 bytes ours.
            int per = 16;
            try { per = Math.Clamp(ch.Service.Session.MaxPduSize - 7, 16, ChunkData); } catch { }
            int count = (data.Length + per - 1) / per;
            if (count > 255) return true;
            for (int i = 0; i < count; i++)
            {
                var part = data.AsSpan(i * per, Math.Min(per, data.Length - i * per));
                byte[] chunk = [(byte)id, (byte)(id >> 8), (byte)i, (byte)count, .. part];
                var r = await ch.WriteValueWithResultAsync(chunk.AsBuffer(), GattWriteOption.WriteWithResponse).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (r.Status != GattCommunicationStatus.Success) { Log.Write($"ble write {addr:X12}: {r.Status}"); return false; }
            }
            lastUse[addr] = DateTime.UtcNow;
            return true;
        }
        catch (Exception e) { Log.Write($"ble write {addr:X12}: {e.Message}"); return false; }
    }

    async Task<GattCharacteristic?> Link(ulong addr, BluetoothAddressType type)
    {
        if (links.TryGetValue(addr, out var c)) return c;
        // Phones advertise from a random (private) address: connecting needs the address type too.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        BluetoothLEDevice? dev = null;
        try
        {
            dev = await BluetoothLEDevice.FromBluetoothAddressAsync(addr, type).AsTask(cts.Token);
            if (dev == null) { Log.Write($"ble link {addr:X12}: device not found"); return null; }
            var svc = await dev.GetGattServicesForUuidAsync(ServiceUuid, BluetoothCacheMode.Uncached).AsTask(cts.Token);
            if (svc.Status != GattCommunicationStatus.Success || svc.Services.Count == 0) { Log.Write($"ble link {addr:X12}: services {svc.Status}"); dev.Dispose(); return null; }
            var chs = await svc.Services[0].GetCharacteristicsForUuidAsync(MessageUuid, BluetoothCacheMode.Uncached).AsTask(cts.Token);
            if (chs.Status != GattCommunicationStatus.Success || chs.Characteristics.Count == 0) { Log.Write($"ble link {addr:X12}: characteristic {chs.Status}"); dev.Dispose(); return null; }
            // Keep the link up between messages; otherwise Windows drops it after a few idle seconds and every
            // message pays for a fresh connect.
            try { svc.Services[0].Session.MaintainConnection = true; } catch { }
            Log.Write($"ble link {addr:X12}: up");
            return links[addr] = chs.Characteristics[0];
        }
        catch (Exception e) { Log.Write($"ble link {addr:X12}: {e.Message}"); dev?.Dispose(); return null; }
    }

    void Drop(ulong addr)
    {
        if (links.TryRemove(addr, out var c))
            try { c.Service.Session.MaintainConnection = false; c.Service.Device.Dispose(); } catch { }
    }

    async void OnWrite(GattLocalCharacteristic sender, GattWriteRequestedEventArgs args)
    {
        using var deferral = args.GetDeferral();
        try
        {
            var req = await args.GetRequestAsync();
            if (req == null) return;
            var v = req.Value.ToArray();
            if (req.Option == GattWriteOption.WriteWithResponse) req.Respond();
            if (v.Length < 5) return;
            int id = v[0] | (v[1] << 8), idx = v[2], count = v[3];
            if (count == 0 || idx >= count) return;
            var key = args.Session.DeviceId.Id + "/" + id;
            var parts = partial.GetOrAdd(key, _ => new byte[]?[count]);
            if (parts.Length != count) return;
            parts[idx] = v[4..];
            if (parts.Any(p => p == null)) return;
            partial.TryRemove(key, out _);
            deliver(Encoding.UTF8.GetString(parts.SelectMany(p => p!).ToArray()));
            if (partial.Count > 64) partial.Clear(); // drop stale halves
        }
        catch (Exception e) { Log.Write("ble read: " + e.Message); }
    }

    public void Dispose() { beaconTimer?.Dispose(); Stop(); }
}
