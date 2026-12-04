package dev.soundbeam

import android.content.Context
import android.database.ContentObserver
import android.media.AudioManager
import android.media.VolumeProvider
import android.media.session.MediaSession
import android.media.session.PlaybackState
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch

/**
 * While streaming, the phone's volume buttons control the speakers - and only the speakers.
 *
 * 1. A media session with *remote* playback receives volume-key presses (and shows a SoundBeam
 *    slider in the volume panel). Each press moves every active speaker by one step.
 * 2. Android gives the keys to whichever media app most recently started playing, so when YouTube
 *    or another app starts, pauses or changes track, we claim the keys back.
 * 3. If a press still reaches the phone's own media volume, we apply that step to the speakers,
 *    put the phone's volume straight back, and claim the keys again.
 */
class VolumeKeys(private val ctx: Context) {
    private val main = Handler(Looper.getMainLooper())
    private val am = ctx.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private var session: MediaSession? = null
    private var provider: VolumeProvider? = null
    private var observer: ContentObserver? = null
    private var lockedIndex = 0
    private val jobs = ArrayList<Job>()

    fun start() {
        val p = object : VolumeProvider(VOLUME_CONTROL_ABSOLUTE, 100, Engine.masterVolume()) {
            override fun onAdjustVolume(direction: Int) {
                if (direction != 0) Engine.adjustAllVolumes(direction * STEP)
                currentVolume = Engine.masterVolume()
            }

            override fun onSetVolumeTo(volume: Int) {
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
        // Another app starting/pausing/changing track takes the keys: take them back
        jobs += Engine.scope.launch {
            Engine.nowPlaying.collectLatest {
                delay(400) // let that app's own state change land first
                main.post { claimKeys() }
            }
        }

        // Safety net: a press that changed the phone's media volume goes to the speakers instead
        lockedIndex = am.getStreamVolume(AudioManager.STREAM_MUSIC)
        val o = object : ContentObserver(main) {
            override fun onChange(selfChange: Boolean) {
                val now = am.getStreamVolume(AudioManager.STREAM_MUSIC)
                val delta = now - lockedIndex
                if (delta == 0) return
                runCatching { am.setStreamVolume(AudioManager.STREAM_MUSIC, lockedIndex, 0) } // phone stays put
                Engine.adjustAllVolumes(if (delta > 0) STEP else -STEP)
                claimKeys()
            }
        }
        ctx.contentResolver.registerContentObserver(Settings.System.CONTENT_URI, true, o)
        observer = o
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
    }
}
