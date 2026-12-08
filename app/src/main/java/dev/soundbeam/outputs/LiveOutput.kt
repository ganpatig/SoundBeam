package dev.soundbeam.outputs

import android.os.SystemClock
import dev.soundbeam.Engine
import dev.soundbeam.audio.CHANNELS
import dev.soundbeam.audio.SAMPLE_RATE
import dev.soundbeam.core.Device
import dev.soundbeam.core.NowPlaying
import dev.soundbeam.core.Output
import dev.soundbeam.core.Protocol
import dev.soundbeam.core.StreamEnv
import dev.soundbeam.live.LiveSender
import org.json.JSONObject
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/**
 * Streams with the low-latency SoundBeam Live protocol: to a friend's phone (Watch together) or
 * to a SoundBeam Receiver on a Fire TV / Android TV. With no delay set, audio is sent straight
 * from the capture thread; a delay (from auto-sync or the slider) holds it in a small queue.
 */
class LiveOutput(device: Device) : Output(device) {
    private class Block(val at: Long, val pcm: ShortArray)

    @Volatile private var sender: LiveSender? = null
    @Volatile private var stopped = false
    @Volatile private var delayMs = 0
    private val queue = ArrayBlockingQueue<Block>(4000)
    private var gain = 1f
    private lateinit var env: StreamEnv

    override fun start(env: StreamEnv) {
        this.env = env
        val s = LiveSender(device.host, device.port, Engine.phoneName, SAMPLE_RATE, CHANNELS)
        s.gain = gain
        s.sendInfo()
        sender = s
        thread(isDaemon = true, name = "live-info") {
            while (!stopped) {
                try { Thread.sleep(1000) } catch (_: InterruptedException) { break }
                sender?.sendInfo()
            }
        }
        thread(isDaemon = true, name = "live-delay") { delayLoop() }
        Engine.nowPlaying.value?.let { onMetadata(it) }
    }

    override fun onPcm(pcm: ShortArray, len: Int) {
        val s = sender ?: return
        if (delayMs == 0 && queue.isEmpty()) {
            s.send(pcm, len) // no queue, no extra delay
        } else {
            val b = Block(SystemClock.elapsedRealtime(), pcm.copyOf(len))
            if (!queue.offer(b)) { queue.poll(); queue.offer(b) }
        }
    }

    private fun delayLoop() {
        while (!stopped) {
            val b = try { queue.poll(200, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) { break } ?: continue
            val wait = b.at + delayMs - SystemClock.elapsedRealtime()
            if (wait > 0) try { Thread.sleep(minOf(wait, 10_000)) } catch (_: InterruptedException) { break }
            sender?.send(b.pcm, b.pcm.size)
        }
    }

    override fun setDelayMs(ms: Int) {
        delayMs = ms.coerceAtLeast(0)
    }

    override fun setVolume(percent: Int) {
        gain = percent.coerceIn(0, 100) / 100f
        sender?.gain = gain
    }

    override fun onMetadata(np: NowPlaying) {
        if (device.protocol != Protocol.RECEIVER) return // a friend's phone has no now-playing screen
        val s = sender ?: return
        val art = if (::env.isInitialized) env.artworkUrl() else null
        val j = JSONObject()
            .put("title", np.title ?: "")
            .put("artist", np.artist ?: "")
            .put("album", np.album ?: "")
            .put("artworkUrl", art ?: "")
            .put("isPlaying", np.playing)
        s.sendMeta(j.toString())
    }

    override fun abandon() {
        stopped = true
        queue.clear()
        sender?.close()
        sender = null
    }

    override fun stop() {
        stopped = true
        queue.clear()
        sender?.let {
            it.sendStop()
            it.close()
        }
        sender = null
    }
}
