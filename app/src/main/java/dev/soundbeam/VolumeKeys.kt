package dev.soundbeam

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.database.ContentObserver
import android.media.AudioManager
import android.media.VolumeProvider
import android.media.session.MediaSession
import android.media.session.PlaybackState
import android.os.Build
import android.os.Handler
import android.os.Looper
import android.os.SystemClock
import android.provider.Settings
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlin.math.abs
import kotlin.math.sign

/**
 * While streaming, the phone's volume buttons control the speakers - and only the speakers.
 *
 * 1. A media session with *remote* playback receives volume-key presses (and shows a SoundBeam
 *    slider in the volume panel). Each press moves every active speaker by one step.
 * 2. Android gives the keys to whichever media app most recently started playing (e.g. YouTube),
 *    so we claim them back regularly - never while the user is pressing.
 * 3. A press that still reaches the phone's media volume is caught from Android's per-change
 *    volume event (old and new value of that one press, so quick presses are never merged or
 *    lost), applied to the speakers, and the phone's volume is put straight back.
 */
class VolumeKeys(private val ctx: Context) {
    private val main = Handler(Looper.getMainLooper())
    private val am = ctx.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private var session: MediaSession? = null
    private var provider: VolumeProvider? = null
    private var observer: ContentObserver? = null
    private var receiver: BroadcastReceiver? = null
    private var lockedIndex = 0
    @Volatile private var lastPressAt = 0L
    @Volatile private var lastEventAt = 0L
    private val jobs = ArrayList<Job>()

    fun start() {
        val p = object : VolumeProvider(VOLUME_CONTROL_ABSOLUTE, 100, Engine.masterVolume()) {
            override fun onAdjustVolume(direction: Int) {
                lastPressAt = SystemClock.elapsedRealtime()
                if (direction != 0) Engine.adjustAllVolumes(direction * STEP)
                currentVolume = Engine.masterVolume()
            }

            override fun onSetVolumeTo(volume: Int) {
                lastPressAt = SystemClock.elapsedRealtime()
                Engine.setMasterVolume(volume)
                currentVolume = Engine.masterVolume()
            }
        }
        provider = p
        session = MediaSession(ctx, "SoundBeam").apply {
            setPlaybackToRemote(p)
            setCallback(object : MediaSession.Callback() {
                override fun onPlay() = Engine.mediaCommand("play")
                override fun onPause() = Engine.mediaCommand("pause")
                override fun onSkipToNext() = Engine.mediaCommand("next")
                override fun onSkipToPrevious() = Engine.mediaCommand("previous")
            })
            isActive = true
        }
        claimKeys()

        // Keep the system slider in step when volumes change in the app
        jobs += Engine.scope.launch {
            Engine.volumes.collectLatest { main.post { provider?.currentVolume = Engine.masterVolume() } }
        }
        // Take the keys back whenever another app starts/pauses/changes track ...
        jobs += Engine.scope.launch {
            Engine.nowPlaying.collectLatest {
                delay(400)
                main.post { claimKeysIfIdle() }
            }
        }
        // ... and every couple of seconds anyway (works without notification access too)
        jobs += Engine.scope.launch {
            while (isActive) {
                delay(2000)
                main.post { claimKeysIfIdle() }
            }
        }

        lockedIndex = am.getStreamVolume(AudioManager.STREAM_MUSIC)

        // Primary safety net: one event per volume change, carrying that change's old and new value
        val r = object : BroadcastReceiver() {
            override fun onReceive(c: Context, i: Intent) {
                if (i.getIntExtra(EXTRA_STREAM_TYPE, -1) != AudioManager.STREAM_MUSIC) return
                val now = i.getIntExtra(EXTRA_VALUE, -1)
                val prev = i.getIntExtra(EXTRA_PREV_VALUE, -1)
                lastEventAt = SystemClock.elapsedRealtime()
                if (now < 0 || prev < 0 || now == prev) return
                if (now == lockedIndex) return // our own restore
                onPhoneVolumePressed(now - prev)
            }
        }
        val filter = IntentFilter(VOLUME_CHANGED_ACTION)
        if (Build.VERSION.SDK_INT >= 33) ctx.registerReceiver(r, filter, Context.RECEIVER_EXPORTED) else ctx.registerReceiver(r, filter)
        receiver = r

        // Backup for phones that don't send that event: compare readings (only if no event came)
        val o = object : ContentObserver(main) {
            override fun onChange(selfChange: Boolean) {
                main.postDelayed({
                    if (SystemClock.elapsedRealtime() - lastEventAt < 1000) return@postDelayed
                    val now = am.getStreamVolume(AudioManager.STREAM_MUSIC)
                    if (now != lockedIndex) onPhoneVolumePressed(now - lockedIndex)
                }, 150)
            }
        }
        ctx.contentResolver.registerContentObserver(Settings.System.CONTENT_URI, true, o)
        observer = o
    }

    /** A press changed the phone's own volume: move the speakers instead and undo it on the phone. */
    private fun onPhoneVolumePressed(delta: Int) {
        lastPressAt = SystemClock.elapsedRealtime()
        val steps = abs(delta).coerceAtMost(4)
        Engine.adjustAllVolumes(delta.sign * steps * STEP)
        runCatching { am.setStreamVolume(AudioManager.STREAM_MUSIC, lockedIndex, 0) }
        main.removeCallbacks(reclaimAfterPress)
        main.postDelayed(reclaimAfterPress, 700)
    }

    private val reclaimAfterPress = Runnable { claimKeysIfIdle() }

    private fun claimKeysIfIdle() {
        // Re-claiming flips our session through "paused" for an instant; don't do it mid-press
        if (SystemClock.elapsedRealtime() - lastPressAt < 600) {
            main.removeCallbacks(reclaimAfterPress)
            main.postDelayed(reclaimAfterPress, 600)
            return
        }
        claimKeys()
    }

    /**
     * Android routes volume keys to the most recently *activated* playing session, so briefly
     * leaving and re-entering the playing state puts SoundBeam back in front.
     */
    private fun claimKeys() {
        val s = session ?: return
        s.setPlaybackState(PlaybackState.Builder().setState(PlaybackState.STATE_PAUSED, PlaybackState.PLAYBACK_POSITION_UNKNOWN, 0f).build())
        s.setPlaybackState(PlaybackState.Builder().setState(PlaybackState.STATE_PLAYING, PlaybackState.PLAYBACK_POSITION_UNKNOWN, 1f).build())
    }

    fun stop() {
        jobs.forEach { it.cancel() }
        jobs.clear()
        main.removeCallbacks(reclaimAfterPress)
        receiver?.let { runCatching { ctx.unregisterReceiver(it) } }
        receiver = null
        observer?.let { ctx.contentResolver.unregisterContentObserver(it) }
        observer = null
        session?.let {
            it.isActive = false
            it.release()
        }
        session = null
        provider = null
    }

    companion object {
        const val STEP = 5
        // Android's (long-standing, non-SDK) per-change volume broadcast and its extras
        private const val VOLUME_CHANGED_ACTION = "android.media.VOLUME_CHANGED_ACTION"
        private const val EXTRA_STREAM_TYPE = "android.media.EXTRA_VOLUME_STREAM_TYPE"
        private const val EXTRA_VALUE = "android.media.EXTRA_VOLUME_STREAM_VALUE"
        private const val EXTRA_PREV_VALUE = "android.media.EXTRA_PREV_VOLUME_STREAM_VALUE"
    }
}
