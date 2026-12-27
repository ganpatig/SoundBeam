package dev.soundbeam.live

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTimestamp
import android.media.AudioTrack
import kotlin.math.roundToInt

/**
 * How long the picture waits for this phone's own sound.
 *
 * A player shows each picture when its sound comes out of the speaker or the headphones. That's some time after Android
 * took the sound from it, and up to 300 ms with Bluetooth. SoundBeam hears the sound when Android takes it, so that much
 * time a friend's phone has to be in step with the picture.
 */
object PictureDelay {
    /** @property ms from when Android takes a film's sound until it's heard @property step so much of it Android takes at a time (ms) */
    class Own(val ms: Int, val step: Double)

    /**
     * How long that takes, as Android tells players too, or null if it can't say.
     * Found out by playing silence for about a second in the way films are played. Blocks.
     *
     * It calls itself a beep, so that headphones don't follow it as they follow music. With that Android would send it another
     * way than a film, unless it's told to save power as it does for films by itself.
     */
    fun measure(): Own? = runCatching {
        val rate = AudioTrack.getNativeOutputSampleRate(AudioManager.STREAM_MUSIC)
        val least = AudioTrack.getMinBufferSize(rate, AudioFormat.CHANNEL_OUT_STEREO, AudioFormat.ENCODING_PCM_16BIT)
        val track = AudioTrack.Builder()
            .setAudioAttributes(AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_SONIFICATION).build())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
            .setBufferSizeInBytes(maxOf(least, rate / 4 * 4)) // a player's usual quarter of a second
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_POWER_SAVING)
            .setTransferMode(AudioTrack.MODE_STREAM)
            .build()
        try {
            val quiet = ShortArray(rate / 10 * 2)
            val pace = Pace(rate)
            val stamp = AudioTimestamp()
            val seen = ArrayList<Double>()
            val steps = ArrayList<Long>()
            var last = 0L
            track.play()
            val began = System.nanoTime()
            var nap = 0
            while (seen.size < 60) {
                while (track.write(quiet, 0, quiet.size, AudioTrack.WRITE_NON_BLOCKING) == quiet.size) Unit
                val t = System.nanoTime()
                if (t - began > 2_500_000_000L) break
                val head = track.playbackHeadPosition.toLong()
                pace.saw(head, t)
                if (head != last) {
                    if (t - began > 500_000_000L) steps += head - last
                    last = head
                }
                val taken = pace.due(t)
                if (taken != null && t - began > 500_000_000L && track.getTimestamp(stamp) && stamp.framePosition > 0)
                    seen += (taken - stamp.framePosition) * 1000.0 / rate - (t - stamp.nanoTime) / 1e6
                Thread.sleep(if (nap++ % 3 == 0) 6 else 4)
            }
            if (seen.size < 20 || steps.isEmpty()) null
            else seen.sorted()[seen.size / 2].roundToInt().takeIf { it in 0..1_500 }?.let { Own(it, steps.sorted()[steps.size / 2] * 1000.0 / rate) }
        } finally {
            track.release()
        }
    }.getOrNull()
}
