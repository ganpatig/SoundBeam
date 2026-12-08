package dev.soundbeam.handoff

import android.annotation.SuppressLint
import android.bluetooth.BluetoothA2dp
import android.bluetooth.BluetoothAdapter
import android.bluetooth.BluetoothClass
import android.bluetooth.BluetoothDevice
import android.bluetooth.BluetoothHeadset
import android.bluetooth.BluetoothManager
import android.bluetooth.BluetoothProfile
import android.content.Context
import android.os.SystemClock
import android.util.Log

data class Headset(val mac: String, val name: String, val connected: Boolean)

/**
 * Bluetooth headphone control for a normal (non-system) app. Android has no public "connect these headphones"
 * call, so this tries, in order: the hidden profile connect/disconnect (works on many phones up to Android 12),
 * then restarting Bluetooth (a restart makes the phone drop / auto-reconnect its headphones). Only apps targeting
 * SDK 32 or lower may switch Bluetooth off and on: the GitHub build does, the Google Play build (which has to target
 * the newest SDK) can't, and then only headphones with dual connection (multipoint) switch by themselves.
 */
@SuppressLint("MissingPermission")
class BtControl(private val ctx: Context) {
    private val adapter: BluetoothAdapter? = (ctx.getSystemService(Context.BLUETOOTH_SERVICE) as? BluetoothManager)?.adapter
    /** This build may switch Bluetooth off and on (see above). */
    val canToggle = ctx.applicationInfo.targetSdkVersion <= 32
    @Volatile private var a2dp: BluetoothA2dp? = null
    @Volatile private var headset: BluetoothHeadset? = null

    fun bind() {
        paired = null // Bluetooth (re)started: read the paired devices afresh
        val a = adapter ?: return
        if (!a.isEnabled) return
        val l = object : BluetoothProfile.ServiceListener {
            override fun onServiceConnected(profile: Int, proxy: BluetoothProfile) {
                if (profile == BluetoothProfile.A2DP) a2dp = proxy as BluetoothA2dp
                if (profile == BluetoothProfile.HEADSET) headset = proxy as BluetoothHeadset
            }
            override fun onServiceDisconnected(profile: Int) {
                if (profile == BluetoothProfile.A2DP) a2dp = null
                if (profile == BluetoothProfile.HEADSET) headset = null
            }
        }
        runCatching { a.getProfileProxy(ctx, l, BluetoothProfile.A2DP) }
        runCatching { a.getProfileProxy(ctx, l, BluetoothProfile.HEADSET) }
    }

    val enabled get() = adapter?.isEnabled == true

    private class Device(val address: String, val mac: String, val name: String, val audio: Boolean)
    private class Paired(val addresses: Set<String>, val at: Long, val devices: List<Device>)
    /** Each paired device's name and kind cost a call into Android's Bluetooth service, and the list is checked every
     *  second or so while something happens: read them when the paired devices change (or after a minute), not each time. */
    @Volatile private var paired: Paired? = null

    fun list(): List<Headset> = runCatching {
        val a = adapter ?: return emptyList()
        if (!a.isEnabled) return emptyList()
        val connected = (a2dp?.connectedDevices.orEmpty() + headset?.connectedDevices.orEmpty()).mapTo(HashSet()) { it.address }
        val bonded = a.bondedDevices.orEmpty()
        val now = SystemClock.elapsedRealtime()
        val p = paired?.takeIf { now - it.at < 60_000 && it.addresses.size == bonded.size && bonded.all { d -> d.address in it.addresses } }
            ?: Paired(bonded.mapTo(HashSet()) { it.address }, now, bonded.map {
                Device(it.address, Proto.mac(it.address), it.name ?: it.address, it.bluetoothClass?.majorDeviceClass == BluetoothClass.Device.Major.AUDIO_VIDEO)
            }).also { paired = it }
        p.devices.filter { it.audio || it.address in connected }.map { Headset(it.mac, it.name, it.address in connected) }
    }.getOrElse { Log.w(TAG, "list", it); emptyList() }

    private fun device(mac: String): BluetoothDevice? =
        adapter?.bondedDevices?.firstOrNull { Proto.mac(it.address) == mac }

    fun isConnected(mac: String) = list().any { it.mac == mac && it.connected }

    /** Hidden-API connect / disconnect on both audio profiles. True if a call went through. */
    private fun profileCall(method: String, mac: String): Boolean {
        val d = device(mac) ?: return false
        var ok = false
        for (p in listOfNotNull(a2dp, headset)) {
            runCatching {
                val r = p.javaClass.getMethod(method, BluetoothDevice::class.java).invoke(p, d)
                Log.i(TAG, "$method via ${p.javaClass.simpleName}: $r")
                ok = ok || r == true
            }.onFailure { Log.i(TAG, "$method via ${p.javaClass.simpleName} not allowed: ${it.cause ?: it}") }
        }
        return ok
    }

    fun tryConnect(mac: String) = profileCall("connect", mac)
    fun tryDisconnect(mac: String) = profileCall("disconnect", mac)

    @Suppress("DEPRECATION")
    fun setEnabled(on: Boolean): Boolean = runCatching {
        if (!canToggle) return false // Android ignores it for this build: don't pretend
        val a = adapter ?: return false
        if (on) a.enable() else a.disable()
    }.getOrElse { Log.w(TAG, "setEnabled($on)", it); false }

    fun close() {
        runCatching { adapter?.closeProfileProxy(BluetoothProfile.A2DP, a2dp) }
        runCatching { adapter?.closeProfileProxy(BluetoothProfile.HEADSET, headset) }
    }

    companion object { const val TAG = "Handoff" }
}
