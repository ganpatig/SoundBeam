package dev.soundbeam

import android.content.Context
import android.media.AudioAttributes
import android.media.AudioFocusRequest
import android.media.AudioManager
import android.os.Handler
import android.os.Looper
import dev.soundbeam.core.Pauser
import kotlinx.coroutines.delay

/**
 * Pauses whatever app is playing when every speaker has dropped out - the way an iPhone pauses
 * when its AirPlay speaker disappears - and lets it carry on when they are back.
 *
 * Taking short-term audio focus makes well-behaved players (YouTube, Spotify, ...) pause, and
 * giving it back makes them continue: exactly what happens during a phone call. Players that
 * ignore audio focus are paused through their media controls (needs notification access).
 */
class MusicPauser(ctx: Context) : Pauser {
    private val am = ctx.getSystemService(Context.AUDIO_SERVICE) as AudioManager
    private val main = Handler(Looper.getMainLooper())
    private val attrs = AudioAttributes.Builder()
        .setUsage(AudioAttributes.USAGE_MEDIA)
        .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC)
        .build()
    private var focus: AudioFocusRequest? = null
    private var viaControls = false

    private var holding = false
    private var focusTaken = false

    /** Players that ignore audio focus are still playing a moment later: use their media controls. */
    private val controlsFallback = Runnable {
        synchronized(this) {
            if (!holding || focusTaken) return@Runnable
            if (Engine.nowPlaying.value?.playing == true && Engine.mediaController != null) {
                Engine.mediaCommand("pause")
                viaControls = true
            }
        }
    }

    @Synchronized
    override fun pause() {
        if (holding) return
        holding = true
        focusTaken = false
        val r = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN_TRANSIENT)
            .setAudioAttributes(attrs)
            .setOnAudioFocusChangeListener({ change ->
                // Someone started playing on purpose (the user pressed play): stop holding the music
                if (change == AudioManager.AUDIOFOCUS_LOSS) {
                    synchronized(this) {
                        focus = null
                        focusTaken = true
                    }
                }
            }, main)
            .build()
        val granted = runCatching { am.requestAudioFocus(r) }.getOrNull() == AudioManager.AUDIOFOCUS_REQUEST_GRANTED
        if (granted) focus = r
        main.postDelayed(controlsFallback, if (granted) 800 else 0)
    }

    /** Pauses the music without meaning to carry on (the speaker plays for another device now). Returns when it's quiet. */
    override suspend fun pauseForGood() {
        pause()
        // Most players are quiet within a moment; those that ignore audio focus are paused through their controls a little later
        for (i in 0 until 30) {
            if (!am.isMusicActive) break
            delay(50)
        }
        keepPaused()
    }

    /** The speakers are back soon: the music continues where it stopped. */
    @Synchronized
    override fun resume() {
        main.removeCallbacks(controlsFallback)
        holding = false
        focus?.let { runCatching { am.abandonAudioFocusRequest(it) } }
        focus = null
        if (viaControls) {
            viaControls = false
            Engine.mediaCommand("play")
        }
    }

    /**
     * Lets go without restarting the music (a long drop-out, or streaming stopped meanwhile):
     * taking audio focus for good tells the paused player it should not resume by itself.
     */
    @Synchronized
    override fun keepPaused() {
        main.removeCallbacks(controlsFallback)
        holding = false
        viaControls = false
        val held = focus ?: return
        focus = null
        val permanent = AudioFocusRequest.Builder(AudioManager.AUDIOFOCUS_GAIN)
            .setAudioAttributes(attrs)
            .setOnAudioFocusChangeListener({}, main)
            .build()
        runCatching {
            if (am.requestAudioFocus(permanent) == AudioManager.AUDIOFOCUS_REQUEST_GRANTED) am.abandonAudioFocusRequest(permanent)
        }
        runCatching { am.abandonAudioFocusRequest(held) }
    }
}
