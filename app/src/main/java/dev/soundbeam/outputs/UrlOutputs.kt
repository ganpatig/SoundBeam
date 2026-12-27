package dev.soundbeam.outputs

import android.os.SystemClock
import android.util.Log
import dev.soundbeam.core.Device
import dev.soundbeam.core.Output
import dev.soundbeam.core.StreamEnv
import dev.soundbeam.net.CastClient
import dev.soundbeam.net.CastException
import dev.soundbeam.net.HeosClient
import dev.soundbeam.net.Upnp
import java.io.IOException
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URL
import kotlin.concurrent.thread

private const val TAG = "SoundBeam"

/** A speaker that fetches this phone's stream over HTTP. */
abstract class UrlOutput(device: Device) : Output(device) {
    private var probe: Thread? = null

    /** A stream starts with what was heard in the last seconds, or with silence if nothing was yet: that's played first. */
    override val startsAfterMs get() = delayMs + env.headStartMissingMs

    protected fun titleFor(env: StreamEnv) = env.song?.title?.takeIf { it.isNotBlank() } ?: "SoundBeam"

    /**
     * Notices a speaker that went away (switched off, carried out of range) by checking every 5 s that it still accepts a
     * connection. One paused with its own buttons still does, so music the user paused there never restarts by itself.
     */
    protected fun watchFor(port: Int) {
        if (port <= 0) return
        probe = thread(isDaemon = true, name = "speaker-probe") {
            var misses = 0
            while (!stopping) {
                try { Thread.sleep(5000) } catch (_: InterruptedException) { break }
                if (stopping) break
                val ok = runCatching { Socket().use { it.connect(InetSocketAddress(device.host, port), 2000) } }.isSuccess
                misses = if (ok) 0 else misses + 1
                if (misses >= 3 && !stopping) return@thread env.lost(this, "the speaker stopped answering")
            }
        }
    }

    override fun stop(tell: Boolean) { probe?.interrupt() }
}

private fun portOf(url: String): Int = runCatching { URL(url).let { if (it.port > 0) it.port else it.defaultPort } }.getOrDefault(0)

/** A speaker controlled over UPnP. Its remote, its own app or another device can change the volume: UPnP only tells those who ask. */
abstract class UpnpOutput(device: Device) : UrlOutput(device) {
    protected val r = device.renderer ?: throw IllegalArgumentException("No UPnP description")
    @Volatile protected var playing = false

    override val volumePollMs get() = 2000L
    override fun readVolume() = Upnp.getVolume(r)
    override fun applyVolume(percent: Int) = Upnp.setVolumeAndUnmute(r, percent)

    protected fun plays() {
        playing = true
        watchFor(portOf(r.avTransportUrl))
    }

    override fun stop(tell: Boolean) {
        super.stop(tell)
        if (!playing) return
        playing = false
        if (tell) Upnp.stopOurs(r, env.streamKey)
    }
}

/** Plain DLNA / UPnP renderer: pulls the lossless WAV stream; some (LG TVs among them) won't play an endless WAV, so AAC comes next. */
class DlnaOutput(device: Device) : UpnpOutput(device) {
    override fun start(env: StreamEnv) {
        fun play(url: String, mime: String) =
            Upnp.setUriAndPlay(r, url, Upnp.didl(titleFor(env), env.song?.artist, url, mime, env.artworkUrlFor(device.host), sonosRadio = false))
        try {
            play(env.wavUrlFor(device.host), "audio/wav")
        } catch (wav: IOException) {
            if (stopping) throw wav
            Log.i(TAG, "${device.name}: WAV refused (${wav.message}); trying AAC")
            try { play(env.aacUrlFor(device.host), "audio/aac") } catch (e: IOException) { throw IOException("WAV (${wav.message}), AAC (${e.message})") }
        }
        plays()
    }
}

/**
 * Sonos: plays our AAC stream as an internet radio station (x-rincon-mp3radio), which Sonos
 * buffers well; the current title is delivered as ICY StreamTitle metadata.
 */
class SonosOutput(device: Device) : UpnpOutput(device) {
    override fun start(env: StreamEnv) {
        val uri = env.aacUrlFor(device.host).replaceFirst("http://", "x-rincon-mp3radio://")
        try {
            Upnp.setUriAndPlay(r, uri, Upnp.didl("SoundBeam", null, uri, "audio/aac", env.artworkUrlFor(device.host), sonosRadio = true))
        } catch (e: IOException) {
            if (e.message?.contains("800") == true) throw IOException("this speaker is grouped: choose the group's main speaker instead")
            throw e
        }
        plays()
    }
}

/** Denon / Marantz HEOS via the HEOS CLI "play_stream" command. */
class HeosOutput(device: Device) : UrlOutput(device) {
    private val pid = device.txt["pid"]?.toLongOrNull() ?: throw IllegalArgumentException("No HEOS player id")
    @Volatile private var client: HeosClient? = null

    override val volumePollMs get() = 2000L
    override fun readVolume() = client?.getVolume(pid)
    override fun applyVolume(percent: Int) { client?.setVolume(pid, percent) }

    override fun start(env: StreamEnv) {
        // Only a connected client counts: let go of meanwhile, it's told to stop once this has ended
        val c = HeosClient(device.host).connect()
        client = c
        if (stopping) return
        c.playStream(pid, env.aacUrlFor(device.host))
        watchFor(HeosClient.PORT)
    }

    override fun stop(tell: Boolean) {
        super.stop(tell)
        val c = client ?: return
        client = null
        if (tell) runCatching { c.stop(pid) }
        c.close()
    }
}

/**
 * Google Cast: the Default Media Receiver plays our AAC stream as a live stream, or the lossless WAV stream
 * when the speaker can't play AAC. The speaker fetches the stream from this phone, so one that never asks
 * for it points at the network: a VPN, or a Wi-Fi that keeps devices apart.
 */
class CastOutput(device: Device) : UrlOutput(device) {
    @Volatile private var client: CastClient? = null

    // Chromecasts tell everyone connected when their volume changes, so there's no need to ask more than once.
    override fun readVolume(): Int? = client?.let { c -> c.volume ?: run { c.getStatus(3000); c.volume } }
    override fun applyVolume(percent: Int) { client?.setVolume(percent) }

    override fun start(env: StreamEnv) {
        val c = CastClient(device.host, device.port) { Log.i(TAG, "${device.name}: $it") }
        c.onClosed = { why, ended -> if (!stopping) { if (ended) env.ended(this, why) else env.lost(this, why) } }
        c.onVolume = { v -> if (!stopping) reportVolume(v) }
        try { c.connect() } catch (e: Exception) { c.close(); throw e }
        // Only a connected client counts: let go of meanwhile, it's told to stop once this has ended
        client = c
        if (stopping) return
        val title = titleFor(env)
        val art = env.artworkUrlFor(device.host)
        val since = SystemClock.elapsedRealtime()
        try {
            try {
                c.load(env.aacUrlFor(device.host), "audio/aac", title, env.song?.artist, art)
            } catch (e: CastException) {
                if (!e.format || stopping) throw e
                Log.i(TAG, "${device.name}: AAC refused (${e.message}); trying WAV")
                c.load(env.wavUrlFor(device.host), "audio/wav", title, env.song?.artist, art)
            }
        } catch (e: CastException) {
            // A single speaker fetches the stream itself (a group's leader may be another device, hence the port check)
            if (device.port == 8009 && env.lastFetchBy(device.host) < since) {
                throw CastException("${e.message}. It never asked this phone for the audio: is a VPN on, or is the phone on another Wi-Fi?")
            }
            throw e
        }
    }

    override fun stop(tell: Boolean) {
        super.stop(tell)
        client?.let { if (tell) it.stop() else it.close() }
        client = null
    }
}
