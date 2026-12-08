package dev.soundbeam.handoff

import android.annotation.SuppressLint
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothGatt
import android.bluetooth.BluetoothGattCallback
import android.bluetooth.BluetoothGattCharacteristic
import android.bluetooth.BluetoothGattServer
import android.bluetooth.BluetoothGattServerCallback
import android.bluetooth.BluetoothGattService
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.bluetooth.BluetoothStatusCodes
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.AdvertisingSet
import android.bluetooth.le.AdvertisingSetCallback
import android.bluetooth.le.AdvertisingSetParameters
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.os.Build
import android.os.ParcelUuid
import android.os.SystemClock
import android.util.Log
import java.io.ByteArrayOutputStream
import java.security.MessageDigest
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executors
import java.util.concurrent.ScheduledExecutorService
import org.json.JSONObject
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/**
 * Bluetooth LE path between your own devices, identical to the Windows app: advertise the handoff service with
 * 8 bytes of service data (group tag from the pair code + hash of the device id), run a GATT server with one writable
 * characteristic, and write messages to the other device in chunks of [msgId u16 LE][index][count][data].
 */
@SuppressLint("MissingPermission")
class BleLink(
    private val ctx: Context, private val selfId: String, private val deliver: (String) -> Unit, private val onState: () -> Unit,
    /** A handoff beacon with our group tag was heard (24 bytes, see Beacon). */
    private val onBeacon: (ByteArray) -> Unit = {},
    /** One of the watched headphones sent a Bluetooth LE advert (see [setWatch]). */
    private val onHeadsetHeard: (String) -> Unit = {},
) {
    @Volatile private var watch: List<String> = emptyList()
    /** What this phone's Bluetooth chip can do (found at start, shown in Settings). */
    @Volatile var capabilities = ""; private set
    @Volatile private var hwFilter = true
    @Volatile private var hwBatch = false

    /** Headphone addresses to listen for (a filter in the Bluetooth chip, so it costs nothing until they speak). */
    fun setWatch(macs: List<String>) {
        if (macs == watch) return
        watch = macs
        scanMode = -2 // filters changed: restart the scan
        io.execute { applyScan() }
    }

    /** Null on a device without Bluetooth (SoundBeam installs there too: only switching is missing). */
    private val manager = ctx.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager
    @Volatile var state = "Off"; private set
    @Volatile private var enabled = false
    @Volatile private var tag = ByteArray(4)
    private val selfHash = hashOf(selfId)
    private val selfHex = hex(selfHash)
    private var server: BluetoothGattServer? = null
    // device hash -> every address it was heard from lately (a PC can advertise from two), with when
    private val nearby = ConcurrentHashMap<String, ConcurrentHashMap<String, Pair<BluetoothDevice, Long>>>()
    private val lastGood = ConcurrentHashMap<String, String>()    // device hash -> address that worked last
    private val failedUntil = ConcurrentHashMap<String, Long>()   // device hash -> skip until
    private val links = ConcurrentHashMap<String, Link>()
    private val partial = ConcurrentHashMap<String, Array<ByteArray?>>()
    private val prepared = ConcurrentHashMap<String, ByteArrayOutputStream>()
    private val io = Executors.newSingleThreadExecutor()
    private val msgId = AtomicInteger(0)

    // ---- beacon (connectionless, see Beacon) ----
    @Volatile private var key = ByteArray(32)
    private var beaconSeq = java.util.Random().nextInt(0x10000)
    /** Bytes 10-20 of our state beacon (what it says), to tell a real change from the same state again. */
    private var stateBody: ByteArray? = null
    private var statePayload: ByteArray? = null
    private val beaconLock = Any()
    // Handoff messages on air, newest last: (key, message, due until). A new message goes on air at once (it doesn't
    // wait behind older ones); each stays up to 5 s after it was last sent; a repeat (same request) keeps it on air.
    private val messages = ArrayList<Triple<String, JSONObject, Long>>()
    private var showing: Pair<String, ByteArray>? = null
    @Volatile private var advertised: ByteArray? = null
    @Volatile private var beaconSet: AdvertisingSet? = null
    private val beaconTimer: ScheduledExecutorService = Executors.newSingleThreadScheduledExecutor()
    @Volatile private var beaconInterval = -1

    // ---- power (like Apple's Continuity: slow and cheap while nothing happens, fast around a switch) ----
    /** Screen on, playing, on a call, or a switch going on: scan and advertise fast. Otherwise slow. */
    @Volatile private var active = true
    @Volatile private var scanMode = -1
    @Volatile private var lastScanStart = 0L
    @Volatile private var scanRetry: java.util.concurrent.ScheduledFuture<*>? = null

    /** Playing here: another device asking us to pause or let go can come any moment, and the audio stream to the
     *  headphones takes radio time, so listen all the time (only while playing; balanced or low power otherwise). */
    @Volatile private var playing = false
    /** The headphones are connected here: another device may ask for them any moment, so while idle the chip
     *  passes scan results on at once instead of holding them for up to 5 s. */
    @Volatile private var holding = false

    fun setActive(on: Boolean, playingNow: Boolean = false, holdingNow: Boolean = false) {
        val p = on && playingNow
        if (on == active && p == playing && holdingNow == holding) return
        active = on; playing = p; holding = holdingNow
        io.execute { applyScan() }
        beaconTimer.execute { runCatching { beaconTick() } }
    }

    private class Link(val gatt: BluetoothGatt) {
        @Volatile var ch: BluetoothGattCharacteristic? = null
        @Volatile var chunk = 16
        @Volatile var lastUse = SystemClock.elapsedRealtime()
        @Volatile var connected = CountDownLatch(1)
        @Volatile var mtu = CountDownLatch(1)
        @Volatile var services = CountDownLatch(1)
        @Volatile var written = CountDownLatch(1)
        @Volatile var writeOk = false
        @Volatile var dead = false
    }

    private fun setState(s: String) { if (s != state) { state = s; Log.i(TAG, "bluetooth link: $s"); onState() } }

    fun configure(on: Boolean, code: String) {
        enabled = on
        tag = tagFor(code)
        key = Proto.keyFor(code)
        synchronized(beaconLock) { statePayload = null; stateBody = null; messages.clear(); showing = null; advertised = null }
        nearby.clear()
        restart()
    }

    /** (Re)start advertising, scanning and the GATT server, e.g. after Bluetooth was switched back on. */
    fun restart() = io.execute {
        stopNow()
        if (!enabled) { setState("Off"); return@execute }
        val adapter = manager?.adapter
        if (manager == null || adapter == null || !adapter.isEnabled) { setState("Bluetooth is off"); return@execute }
        try {
            server = manager.openGattServer(ctx, serverCallback)?.apply {
                val svc = BluetoothGattService(SERVICE, BluetoothGattService.SERVICE_TYPE_PRIMARY)
                svc.addCharacteristic(BluetoothGattCharacteristic(MESSAGE,
                    BluetoothGattCharacteristic.PROPERTY_WRITE or BluetoothGattCharacteristic.PROPERTY_WRITE_NO_RESPONSE,
                    BluetoothGattCharacteristic.PERMISSION_WRITE))
                addService(svc)
            }
            hwFilter = adapter.isOffloadedFilteringSupported
            hwBatch = adapter.isOffloadedScanBatchingSupported
            fun m(b: Boolean) = if (b) "✓" else "✗"
            val caps = "Bluetooth LE ✓ · announce ${m(adapter.isMultipleAdvertisementSupported)} · filter in chip ${m(hwFilter)} · batch in chip ${m(hwBatch)} · LE extended ${m(adapter.isLeExtendedAdvertisingSupported)}"
            if (caps != capabilities) { capabilities = caps; Log.i(TAG, "bluetooth: $caps") }
            val adv = adapter.bluetoothLeAdvertiser
            adv?.startAdvertising(
                AdvertiseSettings.Builder().setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_POWER)
                    .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_MEDIUM).setConnectable(true).build(),
                AdvertiseData.Builder().setIncludeDeviceName(false).addServiceData(SERVICE_UUID, tag + selfHash).build(),
                advertiseCallback,
            )
            // The beacon goes in its own advertising set, so it can change without touching the one above.
            adv?.startAdvertisingSet(
                AdvertisingSetParameters.Builder().setLegacyMode(true).setConnectable(false).setScannable(false)
                    .setInterval(AdvertisingSetParameters.INTERVAL_LOW).setTxPowerLevel(AdvertisingSetParameters.TX_POWER_MEDIUM).build(),
                AdvertiseData.Builder().setIncludeDeviceName(false).addManufacturerData(Beacon.COMPANY, ByteArray(Beacon.SIZE)).build(),
                null, null, null, beaconCallback,
            )
            scanMode = -1
            applyScan()
            setState(if (adv == null) "Send only" else "On")
        } catch (e: SecurityException) {
            setState("Needs permission")
        } catch (e: Exception) {
            Log.w(TAG, "ble start", e); setState("Unavailable")
        }
    }

    /**
     * Scanning with filters runs in the Bluetooth chip; the phone only wakes up for our own devices. Idle: low-power
     * mode (a short listen every few seconds; handoff beacons stay on air 5 s, so they're still heard). Android
     * refuses more than 5 scan starts in 30 s, so mode changes are spaced at least 7 s apart.
     */
    private fun applyScan() {
        if (!enabled) return
        val mode = if (playing) ScanSettings.SCAN_MODE_LOW_LATENCY else if (active) ScanSettings.SCAN_MODE_BALANCED else ScanSettings.SCAN_MODE_LOW_POWER
        // Idle and the chip can hold results: wake the phone once every 5 s for all of them, not per advert. Not while
        // the headphones are here (a request for them should be heard at once).
        val batch = !active && hwBatch && !holding
        val want = mode * 2 + (if (batch) 1 else 0)
        if (want == scanMode) return
        val restart = scanMode != -1
        val scanner = manager?.adapter?.takeIf { it.isEnabled }?.bluetoothLeScanner ?: return
        val now = SystemClock.elapsedRealtime()
        val wait = lastScanStart + 7_000 - now
        if (wait > 0) {
            if (scanRetry?.isDone != false) scanRetry = beaconTimer.schedule({ io.execute { applyScan() } }, wait, TimeUnit.MILLISECONDS)
            return
        }
        try {
            if (restart) runCatching { scanner.stopScan(scanCallback) }
            scanner.startScan(
                listOf(
                    ScanFilter.Builder().setServiceData(SERVICE_UUID, tag, byteArrayOf(-1, -1, -1, -1)).build(),
                    ScanFilter.Builder().setManufacturerData(Beacon.COMPANY, tag + ByteArray(Beacon.SIZE - 4),
                        byteArrayOf(-1, -1, -1, -1) + ByteArray(Beacon.SIZE - 4)).build(),
                ) + watch.mapNotNull { mac ->
                    val a = mac.chunked(2).joinToString(":")
                    if (android.bluetooth.BluetoothAdapter.checkBluetoothAddress(a)) ScanFilter.Builder().setDeviceAddress(a).build() else null
                },
                ScanSettings.Builder().setScanMode(mode).apply { if (batch) setReportDelay(5_000) }.build(),
                scanCallback,
            )
            scanMode = want
            lastScanStart = now
            Log.i(TAG, "ble scan: ${if (playing) "fast (playing)" else if (active) "normal" else if (batch) "low power, batched in chip" else "low power"}${if (watch.isNotEmpty()) " + listening for headphones" else ""}")
        } catch (e: SecurityException) { setState("Needs permission") }
    }

    fun stop() = io.execute { stopNow(); setState("Off") }

    private fun stopNow() {
        val adapter = manager?.adapter
        runCatching { adapter?.bluetoothLeAdvertiser?.stopAdvertising(advertiseCallback) }
        runCatching { adapter?.bluetoothLeAdvertiser?.stopAdvertisingSet(beaconCallback) }
        beaconSet = null; advertised = null
        runCatching { adapter?.bluetoothLeScanner?.stopScan(scanCallback) }
        scanMode = -1; beaconInterval = -1
        runCatching { server?.close() }
        server = null
        links.values.forEach { runCatching { it.gatt.close() } }
        links.clear()
    }

    private val advertiseCallback = object : AdvertiseCallback() {
        override fun onStartFailure(errorCode: Int) { Log.i(TAG, "advertise failed $errorCode"); setState("Send only") }
    }

    private val beaconCallback = object : AdvertisingSetCallback() {
        override fun onAdvertisingSetStarted(set: AdvertisingSet?, txPower: Int, status: Int) {
            if (status == ADVERTISE_SUCCESS) { beaconSet = set; advertised = null; beaconInterval = AdvertisingSetParameters.INTERVAL_LOW; beaconTick() }
            else Log.i(TAG, "ble beacon failed $status")
        }
        override fun onAdvertisingSetStopped(set: AdvertisingSet?) { if (set == beaconSet) beaconSet = null }
    }

    /** Our state (the hello message): on air whenever no handoff message is showing. Read at once, not kept. */
    fun setBeaconState(hello: JSONObject) {
        if (!enabled) return
        synchronized(beaconLock) {
            val probe = Beacon.encode(key, tag, selfId, 0, hello) ?: return
            val body = probe.copyOfRange(10, 20)
            if (statePayload != null && body.contentEquals(stateBody)) return
            stateBody = body
            beaconSeq = (beaconSeq + 1) and 0xFFFF
            statePayload = Beacon.encode(key, tag, selfId, beaconSeq, hello) // signed again with the new number
        }
        beaconTimer.execute { runCatching { beaconTick() } }
    }

    private fun keyOf(m: JSONObject) = m.optString("type") + ":" + m.optString("id").ifEmpty { m.optString("h") }

    /** A handoff message: on air at once and for 5 s (phones scan in ~1 s windows every ~4 s); then any older one still
     *  due, then our state. */
    fun queueBeacon(m: JSONObject) {
        if (!enabled) return
        synchronized(beaconLock) {
            val k = keyOf(m)
            val now = SystemClock.elapsedRealtime()
            messages.removeAll { it.first == k || it.third <= now }
            messages.add(Triple(k, m, now + 5_000))
            if (messages.size > 8) messages.removeAt(0)
        }
        beaconTimer.execute { runCatching { beaconTick() } }
    }

    /** Runs when something changes (no fixed timer): puts the right beacon on air at the right rate. */
    private fun beaconTick() {
        val set = beaconSet ?: return
        val want: ByteArray
        val message: Boolean
        synchronized(beaconLock) {
            val now = SystemClock.elapsedRealtime()
            messages.removeAll { it.third <= now }
            // The newest message still due (one that can't go in a beacon is dropped), else our state.
            var p: ByteArray? = null
            while (p == null && messages.isNotEmpty()) {
                val (k, m, _) = messages.last()
                val sh = showing
                if (sh != null && sh.first == k) p = sh.second
                else {
                    beaconSeq = (beaconSeq + 1) and 0xFFFF
                    p = Beacon.encode(key, tag, selfId, beaconSeq, m)
                    if (p != null) showing = k to p else messages.removeAt(messages.size - 1)
                }
            }
            if (p == null) showing = null
            message = p != null
            want = p ?: statePayload ?: return
            // Come back when the message on air is due to go.
            messages.lastOrNull()?.let { beaconTimer.schedule({ runCatching { beaconTick() } }, it.third + 50 - now, TimeUnit.MILLISECONDS) }
        }
        // Handoff messages: every 100 ms. Our state: 250 ms while active, 1 s while idle (Apple-like idle rate).
        val interval = when {
            message -> AdvertisingSetParameters.INTERVAL_LOW
            active -> AdvertisingSetParameters.INTERVAL_MEDIUM
            else -> AdvertisingSetParameters.INTERVAL_HIGH
        }
        if (interval != beaconInterval) {
            beaconInterval = interval
            runCatching {
                set.enableAdvertising(false, 0, 0)
                set.setAdvertisingParameters(AdvertisingSetParameters.Builder().setLegacyMode(true).setConnectable(false).setScannable(false)
                    .setInterval(interval).setTxPowerLevel(AdvertisingSetParameters.TX_POWER_MEDIUM).build())
                set.enableAdvertising(true, 0, 0)
            }.onFailure { Log.i(TAG, "ble beacon rate: $it") }
        }
        synchronized(beaconLock) {
            if (advertised?.contentEquals(want) == true) return
            advertised = want
        }
        set.setAdvertisingData(AdvertiseData.Builder().setIncludeDeviceName(false).addManufacturerData(Beacon.COMPANY, want).build())
    }

    private fun startsWithTag(b: ByteArray): Boolean { val t = tag; return b.size >= 4 && b[0] == t[0] && b[1] == t[1] && b[2] == t[2] && b[3] == t[3] }

    private val scanCallback = object : ScanCallback() {
        override fun onScanResult(callbackType: Int, r: ScanResult) {
            val w = watch
            if (w.isNotEmpty()) { val addr = r.device.address.replace(":", "").uppercase(); if (addr in w) { onHeadsetHeard(addr); return } }
            r.scanRecord?.getManufacturerSpecificData(Beacon.COMPANY)?.let { b ->
                if (b.size == Beacon.SIZE && startsWithTag(b)) {
                    onBeacon(b)
                    // The PC's beacon address is one more place its GATT server may answer.
                    val dev = hex(b, 4, 8)
                    if (dev != selfHex) nearby.getOrPut(dev) { ConcurrentHashMap() }[r.device.address] = r.device to SystemClock.elapsedRealtime()
                }
            }
            val d = r.scanRecord?.getServiceData(SERVICE_UUID) ?: return
            if (d.size < 8 || !startsWithTag(d)) return
            val dev = hex(d, 4, 8)
            if (dev == selfHex) return
            val addrs = nearby.getOrPut(dev) { ConcurrentHashMap() }
            if (addrs.isEmpty()) Log.i(TAG, "ble: heard device $dev (${r.rssi} dBm)")
            // Keep the BluetoothDevice from the scan: it carries the address type (random vs public).
            addrs[r.device.address] = r.device to SystemClock.elapsedRealtime()
        }
        override fun onBatchScanResults(results: MutableList<ScanResult>?) { results?.forEach { onScanResult(ScanSettings.CALLBACK_TYPE_ALL_MATCHES, it) } }
        override fun onScanFailed(errorCode: Int) { Log.i(TAG, "ble scan failed $errorCode") }
    }

    /** Addresses heard in the last 30 s for a device, the one that worked last first. */
    private fun addresses(dev: String): List<BluetoothDevice> {
        val now = SystemClock.elapsedRealtime()
        val m = nearby[dev] ?: return emptyList()
        m.entries.removeIf { now - it.value.second > 30_000 }
        val good = lastGood[dev]
        return m.values.sortedByDescending { if (it.first.address == good) Long.MAX_VALUE else it.second }.map { it.first }
    }

    fun sendAll(packet: String) {
        if (!enabled) return
        val now = SystemClock.elapsedRealtime()
        nearby.keys.filter { addresses(it).isNotEmpty() }.forEach { d -> io.execute { write(d, packet, now) } }
    }

    fun send(peerId: String, packet: String) {
        if (!enabled) return
        val d = hex(hashOf(peerId))
        val now = SystemClock.elapsedRealtime()
        if (addresses(d).isNotEmpty()) io.execute { write(d, packet, now) }
    }

    // ---------- client (sending) ----------

    /**
     * One message to one device. Writes run one at a time, so a message that waited too long behind a slow connect is
     * dropped (it also went by Wi-Fi / internet, and hellos repeat), and a device that didn't answer is skipped for
     * 10 s, so failing connects never pile up.
     */
    private fun write(dev: String, packet: String, queuedAt: Long) {
        val now = SystemClock.elapsedRealtime()
        if (now - queuedAt > 8_000 || now < (failedUntil[dev] ?: 0)) return
        var tries = 0
        for (d in addresses(dev)) {
            if (tries++ >= 3 || SystemClock.elapsedRealtime() - queuedAt > 8_000) break
            if (writeTo(d, packet)) { lastGood[dev] = d.address; failedUntil.remove(dev); return }
            drop(d.address)
        }
        failedUntil[dev] = SystemClock.elapsedRealtime() + 10_000
    }

    private fun writeTo(device: BluetoothDevice, packet: String): Boolean {
        val address = device.address
        val link = link(device) ?: return false
        val data = packet.toByteArray()
        val per = link.chunk
        val count = (data.size + per - 1) / per
        if (count > 255) return true
        val id = msgId.incrementAndGet() and 0xFFFF
        for (i in 0 until count) {
            val part = data.copyOfRange(i * per, minOf(data.size, (i + 1) * per))
            val chunk = byteArrayOf(id.toByte(), (id shr 8).toByte(), i.toByte(), count.toByte()) + part
            link.written = CountDownLatch(1); link.writeOk = false
            val ch = link.ch ?: return false
            val started = if (Build.VERSION.SDK_INT >= 33) {
                link.gatt.writeCharacteristic(ch, chunk, BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT) == BluetoothStatusCodes.SUCCESS
            } else {
                @Suppress("DEPRECATION")
                run { ch.writeType = BluetoothGattCharacteristic.WRITE_TYPE_DEFAULT; ch.value = chunk; link.gatt.writeCharacteristic(ch) }
            }
            if (!started || !link.written.await(3, TimeUnit.SECONDS) || !link.writeOk) {
                Log.i(TAG, "ble write $address failed"); return false
            }
        }
        link.lastUse = SystemClock.elapsedRealtime()
        // Close links nobody used for a while.
        links.entries.filter { SystemClock.elapsedRealtime() - it.value.lastUse > 60_000 }.forEach { drop(it.key) }
        return true
    }

    private fun drop(address: String) { links.remove(address)?.let { runCatching { it.gatt.close() } } }

    private fun link(dev: BluetoothDevice): Link? {
        val address = dev.address
        links[address]?.let { if (!it.dead) return it else drop(address) }
        var link: Link? = null
        val gatt = dev.connectGatt(ctx, false, object : BluetoothGattCallback() {
            override fun onConnectionStateChange(g: BluetoothGatt, status: Int, newState: Int) {
                val l = link ?: return
                if (newState == BluetoothProfile.STATE_CONNECTED) l.connected.countDown()
                else { l.dead = true; l.connected.countDown(); l.mtu.countDown(); l.services.countDown(); l.written.countDown() }
            }
            override fun onMtuChanged(g: BluetoothGatt, mtu: Int, status: Int) {
                link?.let { if (status == BluetoothGatt.GATT_SUCCESS) it.chunk = minOf(180, mtu - 3 - 4); it.mtu.countDown() }
            }
            override fun onServicesDiscovered(g: BluetoothGatt, status: Int) {
                link?.let { it.ch = g.getService(SERVICE)?.getCharacteristic(MESSAGE); it.services.countDown() }
            }
            override fun onCharacteristicWrite(g: BluetoothGatt, c: BluetoothGattCharacteristic, status: Int) {
                link?.let { it.writeOk = status == BluetoothGatt.GATT_SUCCESS; it.written.countDown() }
            }
        }, BluetoothDevice.TRANSPORT_LE) ?: return null
        link = Link(gatt)
        val l = link
        if (!l.connected.await(6, TimeUnit.SECONDS) || l.dead) { Log.i(TAG, "ble link $address: no connection"); runCatching { gatt.close() }; return null }
        if (gatt.requestMtu(247)) l.mtu.await(2, TimeUnit.SECONDS)
        if (!gatt.discoverServices() || !l.services.await(5, TimeUnit.SECONDS) || l.ch == null) {
            Log.i(TAG, "ble link $address: no handoff service"); runCatching { gatt.close() }; return null
        }
        Log.i(TAG, "ble link $address: up")
        links[address] = l
        return l
    }

    // ---------- server (receiving) ----------

    private val serverCallback = object : BluetoothGattServerCallback() {
        override fun onCharacteristicWriteRequest(
            device: BluetoothDevice, requestId: Int, ch: BluetoothGattCharacteristic,
            preparedWrite: Boolean, responseNeeded: Boolean, offset: Int, value: ByteArray?,
        ) {
            if (responseNeeded) runCatching { server?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, offset, value) }
            val v = value ?: return
            if (preparedWrite) {
                // A long write (the sender couldn't raise the MTU): collect until onExecuteWrite.
                prepared.getOrPut(device.address) { ByteArrayOutputStream() }.write(v)
                return
            }
            chunk(device.address, v)
        }

        override fun onExecuteWrite(device: BluetoothDevice, requestId: Int, execute: Boolean) {
            runCatching { server?.sendResponse(device, requestId, BluetoothGatt.GATT_SUCCESS, 0, null) }
            val buf = prepared.remove(device.address) ?: return
            if (execute) chunk(device.address, buf.toByteArray())
        }
    }

    private fun chunk(address: String, v: ByteArray) {
        if (v.size < 5) return
        val id = (v[0].toInt() and 0xFF) or ((v[1].toInt() and 0xFF) shl 8)
        val idx = v[2].toInt() and 0xFF
        val count = v[3].toInt() and 0xFF
        if (count == 0 || idx >= count) return
        val key = "$address/$id"
        val parts = partial.getOrPut(key) { arrayOfNulls(count) }
        if (parts.size != count) return
        parts[idx] = v.copyOfRange(4, v.size)
        if (parts.any { it == null }) return
        partial.remove(key)
        val all = ByteArrayOutputStream().apply { parts.forEach { write(it!!) } }.toByteArray()
        deliver(String(all))
        if (partial.size > 64) partial.clear()
    }

    companion object {
        const val TAG = "Handoff"
        val SERVICE: UUID = UUID.fromString("6b1e0f2a-8d4c-4b6e-9a51-3f2c7d9e4b10")
        val MESSAGE: UUID = UUID.fromString("6b1e0f2b-8d4c-4b6e-9a51-3f2c7d9e4b10")
        private val SERVICE_UUID = ParcelUuid(SERVICE)
        private val HEX = "0123456789ABCDEF".toCharArray()

        fun hashOf(id: String): ByteArray = MessageDigest.getInstance("SHA-256").digest(id.toByteArray()).copyOf(4)
        fun tagFor(code: String): ByteArray =
            Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(Proto.keyFor(code), "HmacSHA256")); doFinal("bluehop-ble".toByteArray()) }.copyOf(4)
        /** Upper-case hex of b[from until to] (runs for every Bluetooth advert heard: no String.format). */
        fun hex(b: ByteArray, from: Int = 0, to: Int = b.size): String {
            val c = CharArray((to - from) * 2)
            for (i in from until to) { val v = b[i].toInt() and 0xFF; c[(i - from) * 2] = HEX[v ushr 4]; c[(i - from) * 2 + 1] = HEX[v and 15] }
            return String(c)
        }
    }
}
