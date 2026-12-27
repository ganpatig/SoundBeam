package dev.soundbeam.handoff

import android.Manifest
import android.annotation.SuppressLint
import android.bluetooth.BluetoothAdapter
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.content.pm.PackageManager
import android.media.AudioManager
import android.media.AudioPlaybackConfiguration
import android.os.Build
import android.os.Handler
import android.os.Looper
import androidx.core.content.ContextCompat
import dev.soundbeam.Engine
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.util.UUID

/**
 * Your other devices and this phone's headphones, as long as someone needs them: a screen that shows the list, and all the
 * time once a pair code is set ([HopService] keeps it going then). It tells the [Hub] what happens on this phone: Android
 * wakes it for each of these things, and in between it sleeps.
 */
@SuppressLint("StaticFieldLeak") // the application's context
object Devices {
    /** Null while nobody needs it, or Bluetooth isn't allowed and there's no pair code. */
    @Volatile var hub: Hub? = null
        internal set // the made-up pictures have one of their own
    private val users = HashSet<Any>()
    private var parts: Parts? = null
    private val main = Handler(Looper.getMainLooper())

    fun prefs(c: Context): SharedPreferences = c.getSharedPreferences("handoff", Context.MODE_PRIVATE)
    fun code(c: Context): String = prefs(c).getString("code", "")!!
    fun paired(c: Context) = code(c).isNotEmpty()

    /** What Bluetooth needs ("Nearby devices"; on Android 10 and 11, location). */
    val permissions: Array<String> = if (Build.VERSION.SDK_INT >= 31) arrayOf(Manifest.permission.BLUETOOTH_CONNECT, Manifest.permission.BLUETOOTH_SCAN, Manifest.permission.BLUETOOTH_ADVERTISE)
        else arrayOf(Manifest.permission.ACCESS_FINE_LOCATION)
    fun allowed(c: Context) = permissions.all { c.checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED }

    /** Call on the main thread, as the others here. */
    fun use(c: Context, who: Any) {
        users += who
        if (parts == null) begin(c.applicationContext)
    }

    fun release(who: Any) {
        if (users.remove(who) && users.isEmpty()) end()
    }

    /** Bluetooth was just allowed, or the first pair code set: begins afresh with it. */
    fun restart(c: Context) {
        end()
        if (users.isNotEmpty()) begin(c.applicationContext)
    }

    /** Another pair code means another family of devices. Empty: this phone is on its own again. */
    fun setCode(c: Context, code: String) {
        val had = paired(c)
        prefs(c).edit().putString("code", code).remove("knownPeers").remove("pairKey").apply() // the old ones, and their key
        if (code.isEmpty()) HopService.stop(c)
        val h = hub
        if (had && code.isNotEmpty() && h != null) Engine.scope.launch { h.codeChanged(code) } // making the keys takes a moment
        else restart(c)
        if (code.isNotEmpty()) HopService.start(c)
    }

    private fun begin(c: Context) {
        if (!allowed(c) && !paired(c)) return
        parts = Parts(c).also { hub = it.hub }
        Engine.speakers.peers = hub
        if (Engine.home.isOpen) hub?.watch(true)
        Engine.home.redraw()
    }

    private fun end() {
        val p = parts ?: return
        parts = null
        hub = null
        Engine.speakers.peers = null
        p.close()
        Engine.home.redraw()
    }

    private class Settings(private val p: SharedPreferences) : HubSettings {
        override val name get() = Engine.phoneName
        override val follow get() = p.getBoolean("auto", true)
        override val headset get() = p.getString("headset", null)
        override val announcing: Set<String> get() = p.getStringSet("announcing", emptySet())!!
        override fun addAnnouncing(mac: String) { if (mac !in announcing) p.edit().putStringSet("announcing", announcing + mac).apply() }
    }

    private class Parts(private val c: Context) {
        private val prefs = prefs(c)
        private val scope = Engine.scope
        private val audio = c.getSystemService(AudioManager::class.java)
        private val bt = BtControl(c)
        private val phones = PhoneHeadphones(c, bt, prefs) { Engine.speakers.soundOnSpeakers }
        private val beacons: Beacons?
        val hub: Hub

        init {
            if (prefs.getString("id", "").isNullOrEmpty()) prefs.edit().putString("id", UUID.randomUUID().toString().replace("-", "").take(12)).apply()
            val id = prefs.getString("id", "")!!
            val code = prefs.getString("code", "")!!
            val known = KnownPeers({ prefs.getString("knownPeers", null) }, { prefs.edit().putString("knownPeers", it).apply() })
            Proto.store = prefs
            beacons = if (code.isNotEmpty() && allowed(c)) Beacons(c, scope) else null
            hub = Hub(Settings(prefs), if (code.isEmpty()) NoLink(id) else Net(c, id, code, known, scope, beacons = beacons), phones, known, scope)
            hub.speakers = Engine.speakers
            hub.changed = Engine.home::redraw
            hub.notify = { n -> HopService.tell(c, n) }
            if (allowed(c)) { bt.bind { hub.headphonesChanged(0) }; phones.repair() }
            ContextCompat.registerReceiver(c, bluetooth(), IntentFilter().apply {
                addAction(BluetoothAdapter.ACTION_STATE_CHANGED)
                addAction("android.bluetooth.a2dp.profile.action.CONNECTION_STATE_CHANGED")
                addAction("android.bluetooth.headset.profile.action.CONNECTION_STATE_CHANGED")
            }, ContextCompat.RECEIVER_EXPORTED) // only Android itself can send these
            if (code.isNotEmpty()) listen()
        }

        private var receiver: BroadcastReceiver? = null
        private fun bluetooth() = object : BroadcastReceiver() {
            override fun onReceive(c: Context, i: Intent) {
                if (i.action == BluetoothAdapter.ACTION_STATE_CHANGED && i.getIntExtra(BluetoothAdapter.EXTRA_STATE, 0) == BluetoothAdapter.STATE_ON) {
                    bt.bind { hub.headphonesChanged(0) }
                    beacons?.restarted()
                }
                hub.headphonesChanged()
            }
        }.also { receiver = it }

        // ---- what plays, and calls: only for headphones that follow you between devices

        private var players: AudioManager.AudioPlaybackCallback? = null
        private var calls: Any? = null
        private var active = 0
        private val stopped = Runnable { if (!audio.isMusicActive) hub.setPlaying(false) }

        private fun listen() {
            players = object : AudioManager.AudioPlaybackCallback() {
                override fun onPlaybackConfigChanged(configs: MutableList<AudioPlaybackConfiguration>?) = look(configs?.count(::music) ?: 0)
            }.also { audio.registerAudioPlaybackCallback(it, main) }
            if (audio.isMusicActive) { active = 1; hub.setPlaying(true) }
            if (Build.VERSION.SDK_INT >= 31) {
                val l = AudioManager.OnModeChangedListener { hub.setCall(it in CALL) }
                audio.addOnModeChangedListener(c.mainExecutor, l)
                calls = l
                hub.setCall(audio.mode in CALL)
            }
        }

        /** A beep isn't music, and neither is SoundBeam's own silent test ([dev.soundbeam.live.PictureDelay]). */
        private fun music(p: AudioPlaybackConfiguration) = p.audioAttributes.contentType != android.media.AudioAttributes.CONTENT_TYPE_SONIFICATION &&
            p.audioAttributes.usage.let { it == android.media.AudioAttributes.USAGE_MEDIA || it == android.media.AudioAttributes.USAGE_GAME || it == android.media.AudioAttributes.USAGE_UNKNOWN }

        /** The number of players that are on. A new one is a press of play; when all are off, the music has stopped. */
        private fun look(now: Int) {
            val more = now > active
            active = now
            main.removeCallbacks(stopped)
            if (now == 0) main.postDelayed(stopped, 1_000) // between two songs there's a gap too
            else if (more) { hub.playbackStarted(); hub.setPlaying(true) }
        }

        fun close() {
            main.removeCallbacks(stopped)
            players?.let { audio.unregisterAudioPlaybackCallback(it) }
            if (Build.VERSION.SDK_INT >= 31) (calls as? AudioManager.OnModeChangedListener)?.let { audio.removeOnModeChangedListener(it) }
            receiver?.let { runCatching { c.unregisterReceiver(it) } }
            hub.close()
            bt.close()
        }
    }

    private val CALL = setOf(AudioManager.MODE_RINGTONE, AudioManager.MODE_IN_CALL, AudioManager.MODE_IN_COMMUNICATION)
}

/** No pair code yet: there's nobody to talk to. */
private class NoLink(override val selfId: String) : Link {
    override var received: (JSONObject, Via) -> Unit = { _, _ -> }
    override var networkChanged: () -> Unit = {}
    override var headsetHeard: (String) -> Unit = {}
    override var macs: () -> List<String> = { emptyList() }
    override val clockOff: Long? = null
    override fun tell(m: JSONObject, nearby: Boolean) {}
    override fun send(m: JSONObject, to: String, nearby: Boolean) {}
    override fun listen(nearby: Boolean, eager: Boolean) {}
    override fun watchFor(headsets: List<String>) {}
    override fun open(on: Boolean) {}
    override fun codeChanged(code: String) {}
    override fun close() {}
}
