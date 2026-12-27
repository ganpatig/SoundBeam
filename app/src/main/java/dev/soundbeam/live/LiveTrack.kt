package dev.soundbeam.live

import android.media.AudioAttributes
import android.media.AudioDeviceInfo
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTimestamp
import android.media.AudioTrack
import android.os.Build
import java.io.Closeable
import java.util.concurrent.locks.LockSupport

/**
 * When an output needs its sound. Android's mixer takes it in steps of 2 to 40 ms (the longer ones with Bluetooth), and
 * [due] says how much must be there by now for the next step to find enough: the line through the moments of the last
 * seconds at which it was earliest.
 */
class Pace(private val rate: Int) {
    private var origin = 0L
    private var ahead = Double.NEGATIVE_INFINITY
    private var before = Double.NEGATIVE_INFINITY
    private var since = 0L

    /** The output has taken [head] frames in all. Look often, and not at an even pace, or the steps are seen late. */
    fun saw(head: Long, nanos: Long) {
        if (head == 0L) return // it hasn't begun yet
        if (origin == 0L) {
            origin = nanos
            since = nanos
        }
        val a = head - (nanos - origin) * rate / 1e9
        if (nanos - since > WINDOW) {
            before = ahead
            ahead = a
            since = nanos
        } else if (a > ahead) ahead = a
    }

    /** Frames that must have been written by now, or null as long as nothing has been taken. */
    fun due(nanos: Long): Long? = if (origin == 0L) null else (maxOf(ahead, before) + (nanos - origin) * rate / 1e9).toLong()

    private companion object {
        const val WINDOW = 2_000_000_000L
    }
}

/**
 * This phone's sound output for a friend's film, with as little waiting as Android allows.
 *
 * A player that simply writes first fills Android's whole buffer, and that one is large: 200 ms and more with Bluetooth
 * headphones. This one learns when the mixer comes ([Pace]), and writes each bit just before.
 */
class LiveTrack(private val channels: Int, usage: Int) : Closeable {
    val rate: Int = AudioTrack.getNativeOutputSampleRate(AudioManager.STREAM_MUSIC).takeIf { it in 8_000..192_000 } ?: 48_000
    private val track: AudioTrack
    private val pace = Pace(rate)
    private val room: Int
    private val some: ShortArray
    private var written = 0L
    private var head = 0L
    private var lastHead = 0
    private var movedAt = System.nanoTime()
    private var nap = 0
    private var dry = 0
    private var margin = rate * 8 / 1000

    init {
        val mask = if (channels == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
        val least = AudioTrack.getMinBufferSize(rate, mask, AudioFormat.ENCODING_PCM_16BIT)
        val b = AudioTrack.Builder()
            .setAudioAttributes(AudioAttributes.Builder().setUsage(usage).setContentType(AudioAttributes.CONTENT_TYPE_MOVIE).apply {
                // Android's 3D sound takes its time, and the film's own is in there already
                if (Build.VERSION.SDK_INT >= 32) setSpatializationBehavior(AudioAttributes.SPATIALIZATION_BEHAVIOR_NEVER)
            }.build())
            .setAudioFormat(AudioFormat.Builder().setSampleRate(rate).setChannelMask(mask).setEncoding(AudioFormat.ENCODING_PCM_16BIT).build())
            .setBufferSizeInBytes(maxOf(least, rate / 20 * channels * 2))
            .setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
            .setTransferMode(AudioTrack.MODE_STREAM)
        track = b.build()
        // It starts by itself once it's full: with silence, which is over before the first sound is due
        room = track.setBufferSizeInFrames(minOf(track.bufferCapacityInFrames, rate * 150 / 1000)).let { if (it > 0) it else track.bufferSizeInFrames }
        some = ShortArray(rate / 50 * channels)
        track.play()
        val quiet = ShortArray(room * channels)
        written = (track.write(quiet, 0, quiet.size, AudioTrack.WRITE_NON_BLOCKING).coerceAtLeast(0) / channels).toLong()
        dry = track.underrunCount
    }

    /** Writes what's due by now, taken from [from], and naps until a little more is. */
    fun turn(from: LiveBuffer) {
        val t = System.nanoTime()
        val h = track.playbackHeadPosition
        if (h != lastHead) {
            head += h - lastHead // wraps around on its own
            lastHead = h
            movedAt = t
        } else check(t - movedAt < STUCK) { "the output stands still" }
        pace.saw(head, t)
        pace.due(t)?.let { due ->
            val n = minOf(due + margin - written, room - (written - head), (some.size / channels).toLong()).toInt()
            if (n >= rate / 1000) {
                from.read(some, n)
                val got = track.write(some, 0, n * channels, AudioTrack.WRITE_NON_BLOCKING)
                check(got >= 0) { "error $got" }
                written += got / channels
            }
        }
        LockSupport.parkNanos(NAPS[nap++ % NAPS.size])
    }

    /** Now and then: if the mixer found too little, it gets it a little earlier from now on. */
    fun tune() {
        val d = track.underrunCount
        if (d > dry) margin = minOf(margin + rate * 4 / 1000, rate * 40 / 1000)
        dry = d
    }

    private val stamp = AudioTimestamp()

    /** How long it takes until sound that's written now can be heard (ms), as Android and the headphones say; null: they don't. */
    fun latency(): Double? {
        if (!track.getTimestamp(stamp) || stamp.framePosition <= 0) return null
        val t = System.nanoTime()
        return ((written - stamp.framePosition) * 1000.0 / rate - (t - stamp.nanoTime) / 1e6).takeIf { it in 0.0..2_000.0 }
    }

    /** The part of [latency] before the mixer is due to have it (ms); the rest is Android's and the headphones'. */
    fun waits(): Double = pace.due(System.nanoTime())?.let { (written - it) * 1000.0 / rate } ?: 0.0

    val underruns get() = dry
    val marginMs get() = margin * 1000 / rate

    /** What it plays on now (Android moves it along with everything else). */
    val device: AudioDeviceInfo? get() = track.routedDevice

    override fun close() {
        runCatching { track.pause(); track.flush() }
        track.release()
    }

    private companion object {
        const val STUCK = 1_500_000_000L
        /** Uneven, see [Pace.saw]. */
        val NAPS = longArrayOf(4_000_000, 5_300_000, 3_400_000, 4_700_000, 2_900_000)
    }
}

/** Bluetooth headphones and speakers: they add a delay of their own. */
val AudioDeviceInfo.isBluetooth get() = type == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP || type == AudioDeviceInfo.TYPE_BLUETOOTH_SCO ||
    type == AudioDeviceInfo.TYPE_BLE_HEADSET || type == AudioDeviceInfo.TYPE_BLE_SPEAKER || type == AudioDeviceInfo.TYPE_BLE_BROADCAST
