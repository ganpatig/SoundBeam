package dev.soundbeam.core

import android.os.SystemClock
import android.util.Log
import dev.soundbeam.net.Renderer
import kotlinx.coroutines.delay
import org.json.JSONObject
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

enum class Protocol(val label: String) {
    AIRPLAY2("AirPlay 2"),
    AIRPLAY("AirPlay"),
    CAST("Chromecast"),
    SONOS("Sonos"),
    HEOS("HEOS"),
    DLNA("DLNA"),
    ARIACAST("AriaCast"),
    RECEIVER("SoundBeam Receiver"),
    LIVE("Friend's phone"),
}

/** A receiver found on the network. [id] is stable across scans so settings can be remembered. */
data class Device(
    val id: String,
    val name: String,
    val protocol: Protocol,
    val host: String,
    val port: Int,
    val txt: Map<String, String> = emptyMap(),
    val renderer: Renderer? = null,
    val model: String? = null,
)

/** What another app is currently playing, read from its media session. */
data class NowPlaying(
    val title: String?,
    val artist: String?,
    val album: String?,
    val durationMs: Long,
    val positionMs: Long,
    val positionUpdatedAt: Long, // SystemClock.elapsedRealtime() of positionMs
    val playing: Boolean,
    val artworkJpeg: ByteArray?,
    val sourcePackage: String?,
) {
    fun currentPositionMs(now: Long): Long =
        if (playing) positionMs + (now - positionUpdatedAt) else positionMs

    val displayTitle: String
        get() = listOfNotNull(artist?.takeIf { it.isNotBlank() }, title?.takeIf { it.isNotBlank() })
            .joinToString(" - ")

    // ByteArray in a data class: compare by content where it matters for change detection
    fun sameTrack(o: NowPlaying?) = o != null && o.title == title && o.artist == artist && o.album == album

    override fun equals(other: Any?): Boolean =
        other is NowPlaying && sameTrack(other) && other.playing == playing &&
            other.positionMs == positionMs && other.durationMs == durationMs &&
            (other.artworkJpeg?.size ?: 0) == (artworkJpeg?.size ?: 0)

    override fun hashCode(): Int = (title?.hashCode() ?: 0) * 31 + (artist?.hashCode() ?: 0)
}

/** Everything an output needs to know about the running stream. */
interface StreamEnv {
    val localIp: String
    val httpPort: Int

    /**
     * The secret part of the stream's address, new for every session. Only the speakers get it, so nobody else on the
     * network can listen in on what this phone plays, and no web page open in a browser can reach the stream.
     */
    val streamKey: String
    val wavUrl get() = "http://$localIp:$httpPort/$streamKey/stream.wav"
    val aacUrl get() = "http://$localIp:$httpPort/$streamKey/stream.aac"
    fun artworkUrl(): String?
    val airplay: dev.soundbeam.airplay.AirPlayMaster

    /** This phone's address as the speaker at [host] can reach it: the one on that speaker's own network. */
    fun localIpFor(host: String): String = localIp
    fun wavUrlFor(host: String) = "http://${localIpFor(host)}:$httpPort/$streamKey/stream.wav"
    fun aacUrlFor(host: String) = "http://${localIpFor(host)}:$httpPort/$streamKey/stream.aac"
    fun artworkUrlFor(host: String): String? = artworkUrl()

    /** An output reports that its speaker stopped answering; it's reconnected. */
    fun lost(output: Output, reason: String) {}

    /** The speaker itself ended playback (stopped there, or another app took it over): it isn't reconnected. */
    fun ended(output: Output, reason: String) {}

    /** When [host] last asked this phone's stream server for anything (elapsedRealtime ms), or Long.MIN_VALUE. */
    fun lastFetchBy(host: String): Long = Long.MIN_VALUE

    /** An output's speaker has another volume ([Output.link] has it): its own when playing starts, or someone changed it. */
    fun volumeReported(output: Output) {}

    /** It shows a code to type here (or not any more). */
    fun needsPin(output: Output, waiting: Boolean) {}

    /** The same speaker's UPnP side (Sonos, many TVs and AV receivers), which can say its volume; null if it has none. */
    fun twinOf(device: Device): Renderer? = device.renderer

    /** Makes this phone reachable for AirPlay speakers' buttons and remotes; called before the first AirPlay session starts. */
    fun startRemoteControl() {}

    /** This AirPlay 2 speaker only played over AirPlay 1 so far: ask it that way at once. */
    fun needsAirPlay1(device: Device): Boolean = false
    fun noteAirPlay1(device: Device) {}

    val airPlayBufferMs: Int get() = 500
    val song: NowPlaying? get() = null

    /**
     * A speaker that fetches the stream first gets what was heard in the last seconds. How much of that is still missing,
     * because the stream has only just begun: it plays that long a silence before the sound.
     */
    val headStartMissingMs: Int get() = 0

    /** Runs something in the background. */
    fun run(block: suspend () -> Unit)
}

/**
 * One network speaker that is being fed. [start] runs on a background thread and may block on network I/O. [onPcm] is called
 * on the capture thread with equalised 44.1 kHz stereo PCM and must not block.
 *
 * The speaker's own volume is the one that counts, as with AirPlay on an iPhone: playing starts at the volume the speaker
 * has, and a change made anywhere (its buttons, its own app, another device) shows up here too. What's sent is only what the
 * user changes in SoundBeam.
 */
abstract class Output(val device: Device) {
    /** Tells a change on the speaker from its answer to ours. */
    val link = VolumeLink({ SystemClock.elapsedRealtime() / 1000.0 }, if (device.protocol == Protocol.LIVE) 100 else 50)
    @Volatile var delayMs = 0
        private set

    protected lateinit var env: StreamEnv
        private set
    /** Nobody wants it any more. */
    @Volatile protected var stopping = false
        private set
    @Volatile private var started = false
    /** The user moved the volume while it was connecting: that counts, not what the speaker has. */
    @Volatile private var chosen = false
    private var settled = false
    private val gate = Any()
    private var runs = false
    private val ran = CountDownLatch(1)

    /** Connects and starts playback; null when it plays, else what went wrong. */
    internal fun run(env: StreamEnv): Exception? {
        synchronized(gate) {
            if (stopping) return null
            runs = true
            this.env = env
        }
        try {
            start(env)
            if (stopping) return null
            started = true
            if (!settled) settleVolume()
            if (volumePollMs > 0) env.run { followVolume() }
            env.song?.let { s -> runCatching { onMetadata(s) } }
            return null
        } catch (e: Exception) {
            Log.i("SoundBeam", "${device.name} (${device.protocol.label}) failed: ${e.message}")
            letGo(tell = true)
            return e
        } finally {
            // Let go of while it was still connecting: nothing of it may stay open
            if (stopping) letGo(tell = true)
            ran.countDown()
        }
    }

    private val ending = Any()

    /**
     * [stop], one at a time. Let go of just as it begins to play, it's ended by two threads: the second would close the
     * connection while the first still waits for the speaker to say that it has stopped.
     */
    private fun letGo(tell: Boolean) { synchronized(ending) { runCatching { stop(tell) } } }

    /** Nobody wants it any more. [shutdown] follows. */
    internal fun cancel() = synchronized(gate) { stopping = true }

    /** Stops playing there and closes everything. Returns when the speaker is free again (or doesn't answer). */
    internal fun shutdown(tell: Boolean) {
        val wait = synchronized(gate) { stopping = true; runs }
        letGo(tell)
        if (wait) ran.await(3, TimeUnit.SECONDS)
    }

    protected abstract fun start(env: StreamEnv)

    /**
     * Tells the speaker, if it plays and [tell] is set, and closes the connection. Also called while [start] still runs
     * (closing what it waits for ends it), and then once more after it.
     */
    protected abstract fun stop(tell: Boolean)

    open fun onPcm(pcm: ShortArray, len: Int) {}
    open fun onMetadata(np: NowPlaying) {}
    open fun setDelayMs(ms: Int) { delayMs = ms.coerceAtLeast(0) }

    /** How long after it started the sound can really be heard: until then this phone isn't quieted. */
    open val startsAfterMs: Int get() = delayMs

    // ------------------------------------------------------------------------------ volume

    /** The volume the speaker has now (0 while muted), or null if it can't say. Blocks. */
    protected open fun readVolume(): Int? = null

    /** How often to ask the speaker for its volume; 0 for one that tells by itself, or can't say. */
    protected open val volumePollMs: Long get() = 0

    /** Sends the volume and returns once the speaker has it, so an older value can never overtake a newer one. */
    protected abstract fun applyVolume(percent: Int)

    /** Playing starts at the speaker's own volume; a speaker that can't say gets the one used last time. */
    protected fun settleVolume() {
        settled = true
        val own = if (chosen) null else runCatching { readVolume() }.getOrNull()
        if (own == null) return send(link.value)
        link.takeOver(own)
        env.volumeReported(this)
    }

    /** The speaker says its volume (asked, pushed, or moved with its own buttons). An answer to our own change is ignored. */
    fun reportVolume(percent: Int, asked: Int? = null) { if (link.hear(percent, asked)) env.volumeReported(this) }

    private suspend fun followVolume() {
        while (!stopping) {
            delay(volumePollMs)
            val asked = link.changes
            val v = runCatching { readVolume() }.getOrNull() ?: continue // not answering: the connection notices if it's gone
            if (!stopping) reportVolume(v, asked)
        }
    }

    /** The user picks a volume. Values are sent in order, newest wins, without blocking the caller. */
    fun changeVolume(percent: Int) {
        if (started) send(percent) else { link.remember(percent); chosen = true }
    }

    private fun send(percent: Int) {
        if (!link.choose(percent)) return // it's being sent already: the newest value is taken next
        env.run {
            while (!stopping) {
                val v = link.take() ?: break
                runCatching { applyVolume(v) }.onFailure { Log.i("SoundBeam", "${device.name}: volume failed: ${it.message}") }
                delay(15)
            }
            // Somebody else may have changed it in the same moment: their word counts once ours has settled
            delay((VolumeLink.SETTLE * 1000).toLong() + 50)
            if (!stopping && link.hearLate()) env.volumeReported(this@Output)
        }
    }

    /** Sends a volume now and returns once the speaker has it (for the microphone sync). */
    fun applyVolumeNow(percent: Int) {
        if (!started) return
        link.sent(percent)
        runCatching { applyVolume(percent) }
        link.sent(percent)
    }
}

/** Devices as they're kept between starts. */
object DeviceJson {
    fun write(d: Device): JSONObject = JSONObject().put("id", d.id).put("name", d.name).put("kind", d.protocol.name).put("host", d.host).put("port", d.port)
        .put("txt", JSONObject(d.txt)).putOpt("model", d.model).putOpt("upnp", d.renderer?.toJson())

    fun read(o: JSONObject): Device {
        val txt = o.optJSONObject("txt") ?: JSONObject()
        return Device(o.getString("id"), o.getString("name"), Protocol.valueOf(o.getString("kind")), o.getString("host"), o.getInt("port"),
            txt.keys().asSequence().associateWith { txt.getString(it) }, o.optJSONObject("upnp")?.let(Renderer::fromJson), o.optString("model").ifEmpty { null })
    }
}
