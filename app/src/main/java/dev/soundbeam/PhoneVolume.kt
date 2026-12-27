package dev.soundbeam

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.media.AudioManager.STREAM_MUSIC
import android.os.Build
import android.os.Handler
import android.os.Looper
import kotlin.math.roundToInt

/** Where Android plays music now: the phone itself, or something connected to it. */
data class PhoneOutput(val bluetooth: Boolean = false, /** Its address, if Android tells. */ val mac: String? = null, val wired: Boolean = false)

/** This phone's own sound (its speaker, or what is connected to it): where it plays and how loud, for the list. */
open class PhoneVolume(private val ctx: Context) {
    private val am = ctx.getSystemService(AudioManager::class.java)
    private val most = am.getStreamMaxVolume(STREAM_MUSIC).coerceAtLeast(1)
    private var stop: (() -> Unit)? = null
    /** What was asked for, and the step it became: Android has few steps, and the slider stays where it was let go. */
    @Volatile private var asked = -1 to 0

    private val step get() = if (am.isStreamMute(STREAM_MUSIC)) 0 else am.getStreamVolume(STREAM_MUSIC)

    open val percent: Int get() { val s = step; return asked.let { (at, p) -> if (at == s) p else (s * 100f / most).roundToInt() } }

    open fun set(percent: Int) {
        val s = if (percent <= 0) 0 else (percent * most / 100f).roundToInt().coerceIn(1, most)
        asked = s to percent
        if (s != step) runCatching { am.setStreamVolume(STREAM_MUSIC, s, 0) } // Do Not Disturb can forbid it
    }

    open val output: PhoneOutput
        get() {
            val at = if (Build.VERSION.SDK_INT >= 33) runCatching { am.getAudioDevicesForAttributes(MUSIC).firstOrNull() }.getOrNull() else null
            val all = am.getDevices(AudioManager.GET_DEVICES_OUTPUTS)
            val now = at?.let { a -> all.firstOrNull { it.type == a.type && it.id == a.id } ?: all.firstOrNull { it.type == a.type } ?: a }
                ?: all.firstOrNull { it.type in BLUETOOTH } ?: all.firstOrNull { it.type in WIRED } ?: return PhoneOutput()
            val mac = if (Build.VERSION.SDK_INT >= 28) now.address.uppercase().filter { it.isLetterOrDigit() }.takeIf { it.length == 12 } else null
            return PhoneOutput(now.type in BLUETOOTH, mac, now.type in WIRED)
        }

    /** Tells of every change while the list is open. */
    open fun watch(changed: (() -> Unit)?) {
        stop?.invoke()
        stop = null
        if (changed == null) return
        val r = object : BroadcastReceiver() { override fun onReceive(c: Context, i: Intent) = changed() }
        val f = IntentFilter("android.media.VOLUME_CHANGED_ACTION").apply { addAction("android.media.STREAM_MUTE_CHANGED_ACTION") }
        if (Build.VERSION.SDK_INT >= 33) ctx.registerReceiver(r, f, Context.RECEIVER_NOT_EXPORTED) else ctx.registerReceiver(r, f)
        val main = Handler(Looper.getMainLooper())
        val d = object : AudioDeviceCallback() {
            override fun onAudioDevicesAdded(x: Array<out AudioDeviceInfo>?) = later()
            override fun onAudioDevicesRemoved(x: Array<out AudioDeviceInfo>?) = later()
            private fun later() { main.postDelayed(changed, 300) } // Android needs a moment to route the sound there
        }
        am.registerAudioDeviceCallback(d, main)
        stop = { runCatching { ctx.unregisterReceiver(r) }; am.unregisterAudioDeviceCallback(d) }
    }

    companion object {
        internal val BLUETOOTH = setOf(AudioDeviceInfo.TYPE_BLUETOOTH_A2DP, AudioDeviceInfo.TYPE_HEARING_AID, 26, 27) // LE headset and speaker, since Android 12
        internal val WIRED = setOf(AudioDeviceInfo.TYPE_WIRED_HEADPHONES, AudioDeviceInfo.TYPE_WIRED_HEADSET, AudioDeviceInfo.TYPE_USB_HEADSET, AudioDeviceInfo.TYPE_USB_DEVICE)
        internal val MUSIC = android.media.AudioAttributes.Builder().setUsage(android.media.AudioAttributes.USAGE_MEDIA).build()
    }
}
