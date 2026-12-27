package dev.soundbeam.receiver.live

import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioTrack
import android.os.Build
import android.os.Process
import android.os.SystemClock
import android.util.Log
import dev.soundbeam.receiver.ReceiverState
import dev.soundbeam.receiver.ownCover
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import kotlin.concurrent.thread

/**
 * Low-latency SoundBeam Live receiver for the TV app: UDP PCM into a ~40 ms adaptive jitter buffer
 * and a small AudioTrack. Answers discovery as a "receiver" so the phone app prefers it over AriaCast.
 */
class LiveServer(private val name: String) {
    @Volatile private var running = false
    private var audio: DatagramSocket? = null
    private var discovery: DatagramSocket? = null
    @Volatile private var buffer: JitterBuffer? = null
    @Volatile private var rate = 0
    @Volatile private var channels = 2
    @Volatile private var sender: InetAddress? = null
    @Volatile private var lastPacketAt = 0L
    /** Notified when someone starts to send: until then the player sleeps. */
    private val someone = Object()

    fun start() {
        running = true
        audio = DatagramSocket(null).apply {
            reuseAddress = true
            receiveBufferSize = 256 * 1024
            soTimeout = 500
            bind(InetSocketAddress(LiveProtocol.AUDIO_PORT))
        }
        discovery = DatagramSocket(null).apply {
            reuseAddress = true
            broadcast = true
            soTimeout = 1000
            bind(InetSocketAddress(LiveProtocol.DISCOVERY_PORT))
        }
        thread(name = "live-net") { netLoop() }
        thread(isDaemon = true, name = "live-discovery") { discoveryLoop() }
        thread(name = "live-play") { playLoop() }
    }

    fun stop() {
        running = false
        synchronized(someone) { someone.notifyAll() }
        audio?.close()
        discovery?.close()
    }

    private fun discoveryLoop() {
        val s = discovery ?: return
        val buf = ByteArray(64)
        while (running) {
            try {
                val p = DatagramPacket(buf, buf.size)
                s.receive(p)
                if (!buf.copyOf(p.length).contentEquals(LiveProtocol.PROBE) || !LiveProtocol.isNearby(p.address)) continue
                val reply = JSONObject().put("name", name).put("port", LiveProtocol.AUDIO_PORT)
                    .put("kind", "receiver").toString().toByteArray()
                s.send(DatagramPacket(reply, reply.size, p.address, p.port))
            } catch (_: SocketTimeoutException) {
            } catch (_: Exception) {
                if (!running) break
            }
        }
    }

    private fun netLoop() {
        val s = audio ?: return
        val buf = ByteArray(8192)
        while (running) {
            try {
                val p = DatagramPacket(buf, buf.size)
                s.receive(p)
                val pkt = LiveProtocol.decode(buf, p.length) ?: continue
                val now = SystemClock.elapsedRealtime()
                if (sender != null && sender != p.address && now - lastPacketAt < 2000) continue
                if (sender != p.address) {
                    if (!LiveProtocol.isNearby(p.address)) continue
                    buffer?.clear()
                    synchronized(someone) { sender = p.address; someone.notifyAll() }
                }
                lastPacketAt = now
                when (pkt.type) {
                    LiveProtocol.TYPE_INFO -> ReceiverState.update { it.copy(sender = pkt.text?.take(60), playing = true, error = null) }
                    LiveProtocol.TYPE_META -> runCatching { JSONObject(pkt.text ?: "{}") }.getOrNull()?.let { j ->
                        fun s(k: String) = j.optString(k).take(1000).takeIf { it.isNotEmpty() }
                        ReceiverState.update {
                            it.copy(title = s("title"), artist = s("artist"), album = s("album"), artworkUrl = ownCover(s("artworkUrl"), p.address))
                        }
                    }
                    LiveProtocol.TYPE_STOP -> {
                        sender = null
                        buffer?.clear()
                        ReceiverState.update { it.copy(sender = null, playing = false) }
                    }
                    LiveProtocol.TYPE_AUDIO -> {
                        if (pkt.sampleRate != rate || pkt.channels != channels || buffer == null) {
                            rate = pkt.sampleRate
                            channels = pkt.channels
                            buffer = JitterBuffer(rate, channels)
                        }
                        if (!ReceiverState.current.playing) ReceiverState.update { it.copy(playing = true) }
                        buffer?.push(pkt.seq, pkt.pcm)
                    }
                }
            } catch (_: SocketTimeoutException) {
                if (sender != null && SystemClock.elapsedRealtime() - lastPacketAt > 3000) {
                    sender = null
                    buffer?.clear()
                    ReceiverState.update { it.copy(sender = null, playing = false) }
                }
            } catch (_: Exception) {
                if (!running) break
            }
        }
    }

    private fun playLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        var track: AudioTrack? = null
        var trackRate = 0
        var trackChannels = 0
        try {
            while (running) {
                if (sender == null) {
                    track?.release()
                    track = null
                    synchronized(someone) { while (running && sender == null) someone.wait(2_000) }
                    continue
                }
                val jb = buffer
                if (jb == null) { Thread.sleep(5); continue }
                if (track == null || trackRate != rate || trackChannels != channels) {
                    track?.release()
                    track = null
                    trackRate = rate
                    trackChannels = channels
                    track = try { makeTrack(trackRate, trackChannels).also { it.play() } } catch (e: RuntimeException) {
                        Log.w("SoundBeam", "live: no sound output: $e")
                        Thread.sleep(500)
                        continue
                    }
                }
                val chunk = jb.pull()
                if (chunk == null) Thread.sleep(2) else track.write(chunk, 0, chunk.size)
            }
        } catch (_: InterruptedException) {
        } finally {
            track?.let { runCatching { it.pause(); it.flush() }; it.release() }
        }
    }

    @Suppress("DEPRECATION")
    private fun makeTrack(rate: Int, channels: Int): AudioTrack {
        val mask = if (channels == 1) AudioFormat.CHANNEL_OUT_MONO else AudioFormat.CHANNEL_OUT_STEREO
        val minBuf = AudioTrack.getMinBufferSize(rate, mask, AudioFormat.ENCODING_PCM_16BIT)
        if (Build.VERSION.SDK_INT < 23) {
            return AudioTrack(AudioManager.STREAM_MUSIC, rate, mask, AudioFormat.ENCODING_PCM_16BIT, minBuf, AudioTrack.MODE_STREAM)
        }
        val b = AudioTrack.Builder()
            .setAudioAttributes(
                AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA)
                    .setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build(),
            )
            .setAudioFormat(
                AudioFormat.Builder().setSampleRate(rate).setChannelMask(mask)
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT).build(),
            )
            .setBufferSizeInBytes(minBuf)
            .setTransferMode(AudioTrack.MODE_STREAM)
        if (Build.VERSION.SDK_INT >= 26) b.setPerformanceMode(AudioTrack.PERFORMANCE_MODE_LOW_LATENCY)
        return b.build()
    }
}
