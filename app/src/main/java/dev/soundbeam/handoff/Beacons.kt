package dev.soundbeam.handoff

import android.annotation.SuppressLint
import android.bluetooth.BluetoothManager
import android.bluetooth.le.AdvertiseCallback
import android.bluetooth.le.AdvertiseData
import android.bluetooth.le.AdvertiseSettings
import android.bluetooth.le.ScanCallback
import android.bluetooth.le.ScanFilter
import android.bluetooth.le.ScanResult
import android.bluetooth.le.ScanSettings
import android.content.Context
import android.os.SystemClock
import android.util.Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import org.json.JSONObject
import kotlin.random.Random

/**
 * Handoff messages as Bluetooth advertisements (see [Proto]), for when two devices share no Wi-Fi: no connection to set up,
 * so nothing to fail. On air only for the few seconds of a handoff, and listening only while that could lead somewhere.
 * The Bluetooth chip looks through what it hears by itself: the phone wakes up for SoundBeam's messages alone.
 */
@SuppressLint("MissingPermission") // asked for before the hub starts; without it every call fails quietly
class Beacons(private val ctx: Context, private val scope: CoroutineScope) {
    private class Message(val key: String, val payload: ByteArray, val until: Long)

    /** An advertisement in SoundBeam's form was heard: not yet known whose. */
    var heard: (ByteArray) -> Unit = {}
    /** Headphones from [watch] were heard: they just came out of their case. */
    var addressHeard: (String) -> Unit = {}

    private val adapter get() = (ctx.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter
    private val messages = ArrayList<Message>()
    private var keys: Proto.Keys? = null
    private var selfId = ""
    private var number = Random.nextInt(0x10000)
    private var advertised: ByteArray? = null
    private var next: Job? = null
    private var scanning: Int? = null
    private var stopSoon: Job? = null
    private var watched: List<String> = emptyList()

    @Synchronized fun use(k: Proto.Keys, id: String) {
        keys = k
        selfId = id
        messages.clear()
        show()
    }

    // ------------------------------------------------------------------------------ listening

    private val scan = object : ScanCallback() {
        override fun onScanResult(type: Int, r: ScanResult) {
            r.scanRecord?.getManufacturerSpecificData(Proto.COMPANY)?.let { if (it.size == Proto.BEACON_SIZE) heard(it) }
        }
        override fun onScanFailed(error: Int) {
            Log.i(TAG, "bluetooth: can't listen ($error)")
            synchronized(this@Beacons) { scanning = null }
        }
    }

    @Synchronized fun listen(on: Boolean, eager: Boolean) {
        stopSoon?.cancel()
        // One second in four hears a message that stays on air for five; all the time while someone waits for it
        val mode = if (eager) ScanSettings.SCAN_MODE_LOW_LATENCY else ScanSettings.SCAN_MODE_BALANCED
        if (on) scan(mode)
        // Android allows only a few starts per half minute, so a short break isn't one
        else if (scanning != null) stopSoon = scope.launch { delay(8_000); scan(null) }
    }

    @Synchronized private fun scan(mode: Int?) {
        if (scanning == mode) return
        runCatching {
            val s = adapter?.bluetoothLeScanner ?: return
            if (scanning != null) s.stopScan(scan)
            scanning = null
            if (mode == null) return
            s.startScan(listOf(ScanFilter.Builder().setManufacturerData(Proto.COMPANY, ByteArray(0)).build()), ScanSettings.Builder().setScanMode(mode).build(), scan)
            scanning = mode
        }.onFailure { Log.i(TAG, "bluetooth: can't listen: ${it.message}") }
    }

    private val watch = object : ScanCallback() {
        override fun onScanResult(type: Int, r: ScanResult) = addressHeard(Proto.mac(r.device.address))
    }

    /** Headphones (addresses without colons) to report when heard; none: stop. */
    @Synchronized fun watch(macs: List<String>) {
        if (macs == watched) return
        runCatching {
            val s = adapter?.bluetoothLeScanner ?: return
            if (watched.isNotEmpty()) s.stopScan(watch)
            watched = macs
            if (macs.isNotEmpty()) s.startScan(macs.map { ScanFilter.Builder().setDeviceAddress(it.chunked(2).joinToString(":")).build() },
                ScanSettings.Builder().setScanMode(ScanSettings.SCAN_MODE_BALANCED).build(), watch)
        }.onFailure { Log.i(TAG, "bluetooth: ${it.message}") }
    }

    /** Bluetooth came back on: what was running has ended with it. */
    @Synchronized fun restarted() {
        val mode = scanning
        scanning = null
        watched = emptyList()
        advertised = null
        if (mode != null) scan(mode)
        show()
    }

    // ------------------------------------------------------------------------------ speaking

    /** On air at once; a repeat of the same request just keeps it there. */
    @Synchronized fun say(m: JSONObject) {
        val k = keys ?: return
        number = (number + 1) and 0xFFFF
        val b = Proto.beacon(k, selfId, number, m) ?: return
        val key = "${m.optString("type")}:${m.optString("id").ifEmpty { m.optString("h") }}"
        val now = SystemClock.elapsedRealtime()
        messages.removeAll { it.key == key || it.until <= now }
        messages.add(Message(key, b, now + ON_AIR))
        show()
    }

    private val advertising = object : AdvertiseCallback() {
        override fun onStartFailure(error: Int) { Log.i(TAG, "bluetooth: can't announce ($error)") }
    }

    /** Puts the newest message on air, or nothing. */
    @Synchronized private fun show() {
        val now = SystemClock.elapsedRealtime()
        messages.removeAll { it.until <= now }
        val want = messages.lastOrNull()
        next?.cancel()
        if (want != null) next = scope.launch { delay(want.until - now + 50); show() }
        if (want?.payload.contentEquals(advertised)) return
        runCatching {
            val a = adapter?.bluetoothLeAdvertiser ?: return
            if (advertised != null) a.stopAdvertising(advertising)
            advertised = null
            if (want == null) return
            a.startAdvertising(AdvertiseSettings.Builder().setAdvertiseMode(AdvertiseSettings.ADVERTISE_MODE_LOW_LATENCY)
                .setTxPowerLevel(AdvertiseSettings.ADVERTISE_TX_POWER_HIGH).setConnectable(false).build(),
                AdvertiseData.Builder().addManufacturerData(Proto.COMPANY, want.payload).build(), advertising)
            advertised = want.payload
        }.onFailure { Log.i(TAG, "bluetooth: can't announce: ${it.message}") }
    }

    @Synchronized fun close() {
        messages.clear()
        next?.cancel()
        stopSoon?.cancel()
        show()
        scan(null)
        watch(emptyList())
    }

    private companion object {
        const val TAG = "SoundBeam"
        /** How long a message stays on air after it was last sent (ms). */
        const val ON_AIR = 5_000L
    }
}
