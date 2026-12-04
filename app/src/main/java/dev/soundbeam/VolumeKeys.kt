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
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.launch
import kotlin.math.roundToInt

/**
 * Lets the phone's volume buttons (and Android's volume panel) control the speakers while
 * streaming, the way they control a Chromecast.
 *
 * 1. A media session with *remote* playback: Android sends volume-key presses to it and shows a
 *    "SoundBeam" slider in the volume panel. Each press moves every active speaker by one step,
 *    keeping their balance.
 * 2. Fallback: if another app's session grabs the keys, Android changes the phone's own media
 *    volume instead; we notice that change and pass it on to the speakers.
 */
class VolumeKeys(private val ctx: Context) {
    private val main = Handler(Looper.getMainLooper())
    private val am = ctx.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private var session: MediaSession? = null
    private var provider: VolumeProvider? = null
    private var observer: ContentObserver? = null
    private var lastMusicIndex = 0
    private var syncJob: Job? = null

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
            setPlaybackState(
                PlaybackState.Builder().setState(PlaybackState.STATE_PLAYING, PlaybackState.PLAYBACK_POSITION_UNKNOWN, 1f).build(),
            )
            setCallback(object : MediaSession.Callback() {
                override fun onPlay() = Engine.mediaCommand("play")
                override fun onPause() = Engine.mediaCommand("pause")
                override fun onSkipToNext() = Engine.mediaCommand("next")
                override fun onSkipToPrevious() = Engine.mediaCommand("previous")
            })
            isActive = true
        }

        // Keep the system slider in step when volumes change in the app
        syncJob = Engine.scope.launch {
            Engine.volumes.collectLatest { main.post { provider?.currentVolume = Engine.masterVolume() } }
        }

        // Fallback: phone media volume changes -> speakers
        lastMusicIndex = am.getStreamVolume(AudioManager.STREAM_MUSIC)
        val o = object : ContentObserver(main) {
            override fun onChange(selfChange: Boolean) {
                val now = am.getStreamVolume(AudioManager.STREAM_MUSIC)
                val delta = now - lastMusicIndex
                lastMusicIndex = now
                if (delta == 0) return
                val max = am.getStreamMaxVolume(AudioManager.STREAM_MUSIC).coerceAtLeast(1)
                Engine.adjustAllVolumes((delta * 100.0 / max).roundToInt().coerceIn(-100, 100).let {
                    if (it == 0) delta.coerceIn(-1, 1) * STEP else it
                })
            }
        }
        ctx.contentResolver.registerContentObserver(Settings.System.CONTENT_URI, true, o)
        observer = o
    }

    fun stop() {
        syncJob?.cancel()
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
