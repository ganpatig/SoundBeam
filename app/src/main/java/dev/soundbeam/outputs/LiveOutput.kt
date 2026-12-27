package dev.soundbeam.outputs

import android.os.SystemClock
import android.util.Log
import dev.soundbeam.CaptureService
import dev.soundbeam.Engine
import dev.soundbeam.audio.CHANNELS
import dev.soundbeam.audio.SAMPLE_RATE
import dev.soundbeam.core.Device
import dev.soundbeam.core.NowPlaying
import dev.soundbeam.core.Output
import dev.soundbeam.core.Protocol
import dev.soundbeam.core.StreamEnv
import dev.soundbeam.live.LiveSender
import dev.soundbeam.live.PictureDelay
import org.json.JSONObject
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread
import kotlin.math.roundToInt

/**
 * Streams with the low-latency SoundBeam Live protocol: to a friend's phone (Watch together) or
 * to a SoundBeam Receiver on a Fire TV / Android TV. With no delay set, audio is sent straight
 * from the capture thread; a delay (from auto-sync or the slider) holds it in a small queue.
 *
 * A friend's phone is also told how long the picture waits for this phone's own sound, so it can be in step with it.
 */
class LiveOutput(device: Device) : Output(device) {
    private class Block(val at: Long, val pcm: ShortArray)

    @Volatile private var sender: LiveSender? = null
    private val queue = ArrayBlockingQueue<Block>(4000)
    private val friend = device.protocol == Protocol.LIVE
    /** Silent since then (elapsedRealtime), or 0. */
    private var quietSince = 0L
    @Volatile private var resting = false

    override fun start(env: StreamEnv) {
        val s = LiveSender(device.host, device.port, Engine.phoneName, SAMPLE_RATE, CHANNELS)
        s.gain = link.value / 100f
        s.sendInfo()
        sender = s
        thread(isDaemon = true, name = "live-info") {
            var own: PictureDelay.Own? = null
            var next = 0L
            var places = ""
            while (!stopping) {
                val t = SystemClock.elapsedRealtime()
                // A film begins, or goes on, or this phone's own headphones came or went: the picture waits longer for Bluetooth.
                // Those need a moment to find out how late they are, and the phone is busy just then: soon once more.
                val begins = places != Engine.outputs() || t > next + 30_000
                if (friend && !resting && (begins || t > next)) {
                    places = Engine.outputs()
                    own = PictureDelay.measure()
                    next = t + if (begins) 10_000 else 120_000
                    Log.i("SoundBeam", "live: this phone's own sound is heard ${own?.ms ?: "?"} ms after Android took it (${own?.step?.roundToInt()} at a time), and gets here ${own?.let { CaptureService.lag(it.step) }} ms after that")
                }
                own?.let { sender?.sendDue(it.ms - CaptureService.lag(it.step)) }
                try { Thread.sleep(1000) } catch (_: InterruptedException) { break }
                sender?.sendInfo()
            }
        }
        thread(isDaemon = true, name = "live-delay") { delayLoop() }
    }

    override fun onPcm(pcm: ShortArray, len: Int) {
        val s = sender ?: return
        if (friend && rests(pcm, len)) return
        if (delayMs == 0 && queue.isEmpty()) {
            s.send(pcm, len) // no queue, no extra delay
        } else {
            val b = Block(SystemClock.elapsedRealtime(), pcm.copyOf(len))
            if (!queue.offer(b)) { queue.poll(); queue.offer(b) }
        }
    }

    /** A paused film: silence isn't worth keeping two phones' Wi-Fi awake for. The friend's phone waits, and carries on with the first sound. */
    private fun rests(pcm: ShortArray, len: Int): Boolean {
        val t = SystemClock.elapsedRealtime()
        if ((0 until len).any { pcm[it] != 0.toShort() }) quietSince = 0
        else if (quietSince == 0L) quietSince = t
        resting = quietSince != 0L && t - quietSince > 2_000
        return resting
    }

    private fun delayLoop() {
        while (!stopping) {
            val b = try { queue.poll(200, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) { break } ?: continue
            val wait = b.at + delayMs - SystemClock.elapsedRealtime()
            if (wait > 0) try { Thread.sleep(minOf(wait, 10_000)) } catch (_: InterruptedException) { break }
            sender?.send(b.pcm, b.pcm.size)
        }
    }

    override fun applyVolume(percent: Int) { sender?.gain = percent / 100f }

    override fun onMetadata(np: NowPlaying) {
        if (device.protocol != Protocol.RECEIVER) return // a friend's phone has no now-playing screen
        val s = sender ?: return
        val art = env.artworkUrlFor(device.host)
        val j = JSONObject()
            .put("title", np.title ?: "")
            .put("artist", np.artist ?: "")
            .put("album", np.album ?: "")
            .put("artworkUrl", art ?: "")
            .put("isPlaying", np.playing)
        s.sendMeta(j.toString())
    }

    override fun stop(tell: Boolean) {
        queue.clear()
        sender?.let {
            if (tell) it.sendStop()
            it.close()
        }
        sender = null
    }
}
