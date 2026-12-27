package dev.soundbeam

import android.app.Activity
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.content.SharedPreferences
import android.media.AudioDeviceCallback
import android.media.AudioDeviceInfo
import android.media.AudioManager
import android.media.AudioManager.STREAM_MUSIC
import android.media.AudioPlaybackConfiguration
import android.media.VolumeProvider
import android.media.session.MediaSession
import android.media.session.PlaybackState
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.util.Log
import dev.soundbeam.core.SpeakerEngine
import org.json.JSONObject

/**
 * While a speaker can be heard, the volume keys of this phone move the speakers, and the phone itself is quiet.
 *
 * 1. A media session with remote playback takes the keys, and Android's own volume panel shows the speakers' volume.
 * 2. Android gives the keys to the app that started to play last. So when another app starts something, this session goes
 *    back in front of it: never while a key is held.
 * 3. While the app that plays is on screen, that isn't enough: since Android 15 the keys then change the phone's own volume,
 *    whatever session is in front (and before, if the app asks for it, as YouTube and most players do). So that volume is held
 *    a little above zero, where both keys do change it, and muted. Each change moves the speakers instead and is put back.
 *
 * All of it waits for something to happen: nothing here runs by the clock. It has a thread of its own, so a busy screen
 * never holds up a key.
 */
class VolumeKeys(private val ctx: Context, private val prefs: SharedPreferences) {
    private val am = ctx.getSystemService(AudioManager::class.java)
    private val hand by lazy { Handler(HandlerThread("volume-keys").apply { start() }.looper) }
    private val speakers: SpeakerEngine get() = Engine.speakers

    @Volatile private var wanted = false
    @Volatile private var session: MediaSession? = null
    @Volatile private var provider: VolumeProvider? = null
    private var on = false
    private var pressedAt = NEVER
    @Volatile private var screen: Activity? = null

    /** The phone's own volume before it was held, for each way its sound comes out (speaker, headphones…). Outlives the app. */
    private val before = HashMap<Int, Int>()

    init {
        runCatching { JSONObject(prefs.getString(KEY, "{}")!!).let { j -> j.keys().forEach { before[it.toInt()] = j.getInt(it) } } }
        // The app ended in the middle of playing: the phone gets its volume back now
        if (before.isNotEmpty()) hand.post(::release)
    }

    /** The speakers can be heard (or not any more). */
    fun hold(yes: Boolean) {
        if (yes == wanted) return
        wanted = yes
        hand.post { if (wanted != on) if (wanted) start() else stop() }
    }

    /** The speakers' volume, for Android's panel. */
    fun show(volume: Int) { provider?.let { if (it.currentVolume != volume) it.currentVolume = volume } }

    /** A screen of SoundBeam is in front: its volume keys go straight to the speakers. */
    fun screen(a: Activity?) {
        screen = a
        a?.mediaController = session?.controller
    }

    // ------------------------------------------------------------------------------ taking the keys

    private fun start() {
        on = true
        val p = object : VolumeProvider(VOLUME_CONTROL_ABSOLUTE, 100, speakers.master()) {
            override fun onAdjustVolume(direction: Int) {
                pressedAt = now
                when (direction) {
                    AudioManager.ADJUST_RAISE -> speakers.move(STEP)
                    AudioManager.ADJUST_LOWER -> speakers.move(-STEP)
                    AudioManager.ADJUST_MUTE -> if (speakers.master() > 0) speakers.toggleMute()
                    AudioManager.ADJUST_UNMUTE -> if (speakers.master() == 0) speakers.toggleMute()
                    AudioManager.ADJUST_TOGGLE_MUTE -> speakers.toggleMute()
                }
                currentVolume = speakers.master() // also when nothing moved: Android has drawn its own guess
            }

            override fun onSetVolumeTo(volume: Int) {
                pressedAt = now
                speakers.setMaster(volume)
                currentVolume = speakers.master()
            }
        }
        provider = p
        session = MediaSession(ctx, "SoundBeam").apply {
            setPlaybackToRemote(p)
            setCallback(object : MediaSession.Callback() {
                override fun onPlay() = Engine.mediaCommand("play")
                override fun onPause() = Engine.mediaCommand("pause")
                override fun onStop() = Engine.mediaCommand("stop")
                override fun onSkipToNext() = Engine.mediaCommand("next")
                override fun onSkipToPrevious() = Engine.mediaCommand("previous")
            }, hand)
            setSessionActivity(StatusNote.picker(ctx))
            isActive = true
        }
        claim()
        screen?.let { a -> a.runOnUiThread { a.mediaController = session?.controller } }
        val f = IntentFilter(VOLUME_CHANGED)
        // Only Android itself sends this one: no other app gets to move the speakers with it
        if (Build.VERSION.SDK_INT >= 33) ctx.registerReceiver(changes, f, null, hand, Context.RECEIVER_NOT_EXPORTED) else ctx.registerReceiver(changes, f, null, hand)
        am.registerAudioPlaybackCallback(players, hand)
        am.registerAudioDeviceCallback(outputs, hand)
        quietPhone()
    }

    private fun stop() {
        on = false
        hand.removeCallbacks(again)
        hand.removeCallbacks(answer)
        hand.removeCallbacks(hush)
        runCatching { ctx.unregisterReceiver(changes) }
        am.unregisterAudioPlaybackCallback(players)
        am.unregisterAudioDeviceCallback(outputs)
        screen?.let { a -> a.runOnUiThread { a.mediaController = null } }
        session?.let { it.isActive = false; it.release() }
        session = null
        provider = null
        release()
    }

    private val again = Runnable { claimWhenIdle() }

    /** Another app may have moved in front: back there in a moment, and not between two presses. */
    fun claimSoon(after: Long = 400) {
        if (!wanted) return
        hand.removeCallbacks(again)
        hand.postDelayed(again, after)
    }

    private fun claimWhenIdle() {
        if (!on) return
        if (now - pressedAt < IDLE) claimSoon(IDLE) else claim()
    }

    /** Android puts a session in front when it says it's skipping through its media; saying "playing" again does nothing. */
    private fun claim() {
        val s = session ?: return
        s.setPlaybackState(state(PlaybackState.STATE_FAST_FORWARDING))
        s.setPlaybackState(state(PlaybackState.STATE_PLAYING))
    }

    private fun state(s: Int) = PlaybackState.Builder().setState(s, PlaybackState.PLAYBACK_POSITION_UNKNOWN, 1f)
        .setActions(PlaybackState.ACTION_PLAY_PAUSE or PlaybackState.ACTION_PLAY or PlaybackState.ACTION_PAUSE or PlaybackState.ACTION_SKIP_TO_NEXT or PlaybackState.ACTION_SKIP_TO_PREVIOUS).build()

    private val players = object : AudioManager.AudioPlaybackCallback() {
        private var count = 0
        override fun onPlaybackConfigChanged(configs: MutableList<AudioPlaybackConfiguration>?) {
            val n = configs?.size ?: 0
            if (n > count) claimSoon() // something started
            count = n
        }
    }

    // ------------------------------------------------------------------------------ presses that reach the phone's own volume

    private val caught = CaughtKeys()

    private val changes = object : BroadcastReceiver() {
        override fun onReceive(c: Context, i: Intent) {
            if (!on || i.getIntExtra(STREAM, -1) != STREAM_MUSIC) return
            val from = i.getIntExtra(BEFORE, caught.held)
            val to = i.getIntExtra(VALUE, caught.held)
            if (Log.isLoggable(TAG, Log.DEBUG)) Log.d(TAG, "keys: the phone's volume went from $from to $to")
            if (caught.report(from, to, now)) { hand.removeCallbacks(answer); hand.post(answer) } // behind the reports that wait
        }
    }

    private val answer = Runnable {
        if (on) {
            pressed(caught.answer { put(caught.held) })
            // A press up ends the phone's silence. Where muting it again takes long, a held key would have to wait for that and
            // run on after it's let go: there it's muted once the key is left alone. Until then it's nearly as quiet as it gets.
            hand.removeCallbacks(hush)
            hand.postDelayed(hush, if (slowToMute) IDLE else 0)
        }
    }

    private fun pressed(steps: Int) {
        if (steps == 0) return
        if (Log.isLoggable(TAG, Log.DEBUG)) Log.d(TAG, "keys: pressed $steps")
        pressedAt = now
        // After a hiccup it may be many at once. That mustn't get loud all of a sudden
        speakers.move(steps.coerceIn(-4, 4) * STEP)
        // Android just showed the phone's own volume: show the speakers' instead
        runCatching { session?.controller?.adjustVolume(AudioManager.ADJUST_SAME, AudioManager.FLAG_SHOW_UI) }
        claimSoon(IDLE)
    }

    // ------------------------------------------------------------------------------ the phone's own volume

    private fun put(index: Int) = change { am.setStreamVolume(STREAM_MUSIC, index, 0) }

    private var slowToMute = false
    private val hush = Runnable {
        if (on && Engine.fullySilent.value) {
            val began = now
            change { am.adjustStreamVolume(STREAM_MUSIC, AudioManager.ADJUST_MUTE, 0) }
            slowToMute = now - began > 15
        }
    }

    private inline fun change(how: () -> Unit) {
        try { how() } catch (e: SecurityException) { Log.i(TAG, "volume: ${e.message}") } // Do Not Disturb can forbid it
    }

    private fun quietPhone() {
        val out = output()
        if (out !in before) {
            before[out] = am.getStreamVolume(STREAM_MUSIC)
            save()
        }
        caught.hold(if (Engine.fullySilent.value) MUTED else QUIET)
        put(caught.held)
        hush.run()
    }

    /** No speaker plays any more: the phone's own volume is as it was. */
    private fun release() {
        before.remove(output())?.let { was ->
            // Changed by hand since (after the app was killed): then that counts
            if (am.isStreamMute(STREAM_MUSIC) || am.getStreamVolume(STREAM_MUSIC) <= MUTED) put(was)
            save()
        }
        // The volume of headphones that have left meanwhile: put back when they're used again
        if (before.isNotEmpty()) am.registerAudioDeviceCallback(outputs, hand)
    }

    /** The setting changed while a speaker plays. */
    fun settle() { hand.post { if (on) quietPhone() } }

    /** Every way the sound comes out has a volume of its own. */
    private val outputs = object : AudioDeviceCallback() {
        override fun onAudioDevicesAdded(d: Array<out AudioDeviceInfo>?) = moved()
        override fun onAudioDevicesRemoved(d: Array<out AudioDeviceInfo>?) = moved()
        private fun moved() {
            // Android needs a moment to route the sound there
            hand.postDelayed({
                if (on) quietPhone() else {
                    release()
                    if (before.isEmpty()) am.unregisterAudioDeviceCallback(this)
                }
            }, 300)
        }
    }

    private fun output(): Int {
        if (Build.VERSION.SDK_INT >= 33) runCatching { am.getAudioDevicesForAttributes(PhoneVolume.MUSIC).firstOrNull()?.type }.getOrNull()?.let { return it }
        val there = am.getDevices(AudioManager.GET_DEVICES_OUTPUTS).map { it.type }
        return ORDER.firstOrNull { it in there } ?: AudioDeviceInfo.TYPE_BUILTIN_SPEAKER
    }

    private fun save() = prefs.edit().putString(KEY, JSONObject(before.mapKeys { it.key.toString() }).toString()).apply()

    private val now get() = SystemClock.elapsedRealtime()

    companion object {
        private const val TAG = "SoundBeam"
        const val STEP = 5
        /** The phone's own volume while a speaker plays. Two steps above zero: even two quick presses down change it. */
        private const val MUTED = 2
        /** The same when it isn't to be muted, and can be heard. */
        private const val QUIET = 1
        private const val IDLE = 700L
        private const val NEVER = Long.MIN_VALUE / 2
        private const val KEY = "phoneVolumeBefore"
        // Android's report of every volume change (there since the beginning, though not in the documentation)
        private const val VOLUME_CHANGED = "android.media.VOLUME_CHANGED_ACTION"
        private const val STREAM = "android.media.EXTRA_VOLUME_STREAM_TYPE"
        private const val VALUE = "android.media.EXTRA_VOLUME_STREAM_VALUE"
        private const val BEFORE = "android.media.EXTRA_PREV_VOLUME_STREAM_VALUE"
        private val ORDER = listOf(
            AudioDeviceInfo.TYPE_BLUETOOTH_A2DP, AudioDeviceInfo.TYPE_BLE_HEADSET, AudioDeviceInfo.TYPE_USB_HEADSET, AudioDeviceInfo.TYPE_WIRED_HEADSET,
            AudioDeviceInfo.TYPE_WIRED_HEADPHONES, AudioDeviceInfo.TYPE_USB_DEVICE, AudioDeviceInfo.TYPE_BUILTIN_SPEAKER,
        )
    }
}
