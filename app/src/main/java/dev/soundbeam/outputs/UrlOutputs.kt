package dev.soundbeam.outputs

import dev.soundbeam.Engine
import dev.soundbeam.core.Device
import dev.soundbeam.core.Output
import dev.soundbeam.core.StreamEnv
import dev.soundbeam.net.CastClient
import dev.soundbeam.net.HeosClient
import dev.soundbeam.net.Upnp
import kotlinx.coroutines.launch
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URL
import kotlin.concurrent.thread

/**
 * Notices a speaker that went away (switched off, carried out of range) by checking every 5 s
 * that it still accepts a connection. A speaker paused with its own buttons still does, so
 * SoundBeam never restarts music the user paused on the speaker.
 */
internal class SpeakerProbe(private val host: String, private val port: Int, private val onGone: () -> Unit) {
    @Volatile private var running = false

    fun start() {
        if (port <= 0) return
        running = true
        thread(isDaemon = true, name = "speaker-probe") {
            var misses = 0
            while (running) {
                try { Thread.sleep(5000) } catch (_: InterruptedException) { break }
                if (!running) break
                val ok = runCatching { Socket().use { it.connect(InetSocketAddress(host, port), 2000) } }.isSuccess
                misses = if (ok) 0 else misses + 1
                if (misses >= 3 && running) {
                    running = false
                    onGone()
                }
            }
        }
    }

    fun stop() {
        running = false
    }
}

private fun portOf(url: String): Int = runCatching { URL(url).let { if (it.port > 0) it.port else it.defaultPort } }.getOrDefault(0)

/** Plain DLNA / UPnP renderer: pulls the lossless WAV stream. */
class DlnaOutput(device: Device) : Output(device) {
    private val r = device.renderer ?: throw IllegalArgumentException("No UPnP description")
    @Volatile private var started = false
    private var volume = -1
    private var probe: SpeakerProbe? = null

    override fun start(env: StreamEnv) {
        val np = Engine.nowPlaying.value
        val meta = Upnp.didl(
            np?.title?.takeIf { it.isNotBlank() } ?: "SoundBeam", np?.artist, env.wavUrl, "audio/wav",
            env.artworkUrl(), sonosRadio = false,
        )
        Upnp.setUriAndPlay(r, env.wavUrl, meta)
        started = true
        if (volume >= 0) runCatching { Upnp.setVolume(r, volume) }
        probe = SpeakerProbe(device.host, portOf(r.avTransportUrl)) { env.lost(this, "the speaker stopped answering") }.also { it.start() }
    }

    override fun setVolume(percent: Int) {
        volume = percent
        if (started) Engine.scope.launch { runCatching { Upnp.setVolume(r, percent) } }
    }

    override fun applyVolumeNow(percent: Int) {
        volume = percent
        if (started) runCatching { Upnp.setVolume(r, percent) }
    }

    override fun stop() {
        probe?.stop()
        if (started) runCatching { Upnp.stop(r) }
    }

    override fun abandon() {
        probe?.stop()
        started = false
    }
}

/**
 * Sonos: plays our AAC stream as an internet radio station (x-rincon-mp3radio), which Sonos
 * buffers well; the current title is delivered as ICY StreamTitle metadata.
 */
class SonosOutput(device: Device) : Output(device) {
    private val r = device.renderer ?: throw IllegalArgumentException("No UPnP description")
    @Volatile private var started = false
    private var volume = -1
    private var probe: SpeakerProbe? = null

    override fun start(env: StreamEnv) {
        val uri = env.aacUrl.replaceFirst("http://", "x-rincon-mp3radio://")
        val meta = Upnp.didl("SoundBeam", null, uri, "audio/aac", env.artworkUrl(), sonosRadio = true)
        try {
            Upnp.setUriAndPlay(r, uri, meta)
        } catch (e: IOException) {
            if (e.message?.contains("800") == true) {
                throw IOException("This speaker is grouped - select the group coordinator instead")
            }
            throw e
        }
        started = true
        if (volume >= 0) runCatching { Upnp.setVolume(r, volume) }
        probe = SpeakerProbe(device.host, portOf(r.avTransportUrl)) { env.lost(this, "the speaker stopped answering") }.also { it.start() }
    }

    override fun setVolume(percent: Int) {
        volume = percent
        if (started) Engine.scope.launch { runCatching { Upnp.setVolume(r, percent) } }
    }

    override fun applyVolumeNow(percent: Int) {
        volume = percent
        if (started) runCatching { Upnp.setVolume(r, percent) }
    }

    override fun stop() {
        probe?.stop()
        if (started) runCatching { Upnp.stop(r) }
    }

    override fun abandon() {
        probe?.stop()
        started = false
    }
}

/** Denon / Marantz HEOS via the HEOS CLI "play_stream" command. */
class HeosOutput(device: Device) : Output(device) {
    private val pid = device.txt["pid"]?.toLongOrNull() ?: throw IllegalArgumentException("No HEOS player id")
    private var client: HeosClient? = null
    private var volume = -1
    private var probe: SpeakerProbe? = null

    override fun start(env: StreamEnv) {
        val c = HeosClient(device.host).connect()
        client = c
        c.playStream(pid, env.aacUrl)
        if (volume >= 0) runCatching { c.setVolume(pid, volume) }
        probe = SpeakerProbe(device.host, HeosClient.PORT) { env.lost(this, "the speaker stopped answering") }.also { it.start() }
    }

    override fun setVolume(percent: Int) {
        volume = percent
        client?.let { c -> Engine.scope.launch { runCatching { c.setVolume(pid, percent) } } }
    }

    override fun applyVolumeNow(percent: Int) {
        volume = percent
        client?.let { c -> runCatching { c.setVolume(pid, percent) } }
    }

    override fun stop() {
        probe?.stop()
        client?.let { c ->
            runCatching { c.stop(pid) }
            c.close()
        }
        client = null
    }

    override fun abandon() {
        probe?.stop()
        client?.close()
        client = null
    }
}

/** Google Cast: Default Media Receiver playing our AAC stream as a live stream. */
class CastOutput(device: Device) : Output(device) {
    private var client: CastClient? = null
    private var volume = -1
    @Volatile private var stopping = false

    override fun start(env: StreamEnv) {
        val c = CastClient(device.host, device.port)
        c.onClosed = { why ->
            if (!stopping) env.lost(this, why)
        }
        c.connect()
        client = c
        val np = Engine.nowPlaying.value
        c.load(
            env.aacUrl, "audio/aac",
            np?.title?.takeIf { it.isNotBlank() } ?: "SoundBeam",
            np?.artist, env.artworkUrl(),
        )
        if (volume >= 0) runCatching { c.setVolume(volume) }
    }

    override fun setVolume(percent: Int) {
        volume = percent
        client?.let { c -> Engine.scope.launch { runCatching { c.setVolume(percent) } } }
    }

    override fun applyVolumeNow(percent: Int) {
        volume = percent
        client?.let { c -> runCatching { c.setVolume(percent) } }
    }

    override fun stop() {
        stopping = true
        client?.stop()
        client = null
    }

    override fun abandon() {
        stopping = true
        client?.close()
        client = null
    }
}
