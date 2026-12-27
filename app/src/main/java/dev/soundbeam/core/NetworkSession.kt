package dev.soundbeam.core

import android.content.Context
import android.os.SystemClock
import android.util.Log
import dev.soundbeam.airplay.AirPlayMaster
import dev.soundbeam.airplay.AirPlayOutput
import dev.soundbeam.airplay.Crypto
import dev.soundbeam.airplay.RemoteAction
import dev.soundbeam.airplay.RemoteControl
import dev.soundbeam.airplay.toHex
import dev.soundbeam.audio.AacEncoder
import dev.soundbeam.net.HttpStreamServer
import dev.soundbeam.net.Renderer
import dev.soundbeam.net.localIpAddress
import dev.soundbeam.outputs.AriaCastOutput
import dev.soundbeam.outputs.CastOutput
import dev.soundbeam.outputs.DlnaOutput
import dev.soundbeam.outputs.HeosOutput
import dev.soundbeam.outputs.LiveOutput
import dev.soundbeam.outputs.SonosOutput
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import java.util.concurrent.ConcurrentHashMap

/** What a session needs from the app besides the engine. */
interface SessionApp {
    val airPlayBufferMs: Int
    val airPlayId: String
    val song: NowPlaying?
    fun media(command: String)
}

/**
 * Everything that exists while this phone's sound goes to network speakers: the stream server, the shared AirPlay clock and
 * the connections. Each part starts with the first speaker that needs it: AirPlay speakers never need the stream server or
 * the AAC encoder. The same as NetworkSession.cs on Windows.
 */
class NetworkSession(private val ctx: Context, private val app: SessionApp, private val engine: SpeakerEngine, private val scope: CoroutineScope) : StreamEnv {
    private val gate = Any()
    private val outputs = ConcurrentHashMap<String, Output>()
    @Volatile private var closed = false
    @Volatile private var http: HttpStreamServer? = null
    @Volatile private var aac: AacEncoder? = null
    @Volatile private var clock: AirPlayMaster? = null
    private var remote: RemoteControl? = null
    private var port = 0
    /** When the stream began (elapsedRealtime). */
    @Volatile private var streamSince = 0L
    private var songs: Job? = null
    @Volatile private var ip = localIpAddress(ctx) ?: "127.0.0.1"
    private val hostIps = ConcurrentHashMap<String, String>()
    /** Someone wants every bit of sound at once: a friend's phone in Watch Together. */
    val hurry get() = outputs.values.any { it.device.protocol == Protocol.LIVE }

    override val streamKey: String = Crypto.randomBytes(16).toHex()
    override val localIp get() = ip
    override fun localIpFor(host: String): String = if (host.startsWith("127.")) "127.0.0.1" else hostIps[host] ?: (localIpAddress(ctx, near = host) ?: ip).also { hostIps[host] = it }

    /** The stream server and its encoder start when the first speaker fetches a stream (or a browser may). */
    override val httpPort: Int
        get() = synchronized(gate) {
            if (http == null) {
                check(!closed) { "stopped" }
                val h = HttpStreamServer(streamKey, delayForHost = { host -> outputs.values.firstOrNull { it.device.host == host }?.delayMs ?: 0 },
                    icyTitle = { app.song?.displayTitle?.ifEmpty { null } ?: "SoundBeam" }, artwork = { app.song?.artworkJpeg })
                port = h.start()
                streamSince = SystemClock.elapsedRealtime()
                // A few seconds of silence ahead, so a speaker that connects right away starts with a full buffer
                aac = runCatching { AacEncoder { h.writeAac(it) } }.getOrNull()?.also { e ->
                    ByteArray(17_640).let { quiet -> repeat(HttpStreamServer.HEAD_START_MS / 100) { e.encode(quiet, quiet.size) } }
                }
                http = h
            }
            port
        }

    override val airplay: AirPlayMaster
        get() = synchronized(gate) {
            clock?.let { return it }
            check(!closed) { "stopped" }
            AirPlayMaster { app.airPlayBufferMs }.also { it.start(); clock = it }
        }
    override val airPlayBufferMs get() = app.airPlayBufferMs
    override val headStartMissingMs get() = if (http == null) 0 else (HttpStreamServer.HEAD_START_MS - (SystemClock.elapsedRealtime() - streamSince)).toInt().coerceAtLeast(0)
    override fun needsAirPlay1(device: Device) = engine.needsAirPlay1(device)
    override fun noteAirPlay1(device: Device) = engine.noteAirPlay1(device)

    fun start() {
        // Song changes go to every speaker that shows them; the position again every 10 s (AirPlay's progress bar)
        songs = scope.launch {
            var last: NowPlaying? = null
            var at = 0L
            while (true) {
                val s = app.song
                val t = SystemClock.elapsedRealtime()
                if (s != null && (s != last || t - at > 10_000)) {
                    at = t
                    last = s
                    outputs.values.forEach { o -> runCatching { o.onMetadata(s) } }
                }
                delay(1_000)
            }
        }
    }

    override fun artworkUrl(): String? = artworkUrlFor(ip)
    override fun artworkUrlFor(host: String): String? = app.song?.artworkJpeg?.let { "http://${localIpFor(host)}:$httpPort/$streamKey/artwork.jpg?v=${it.size}" }
    override fun lastFetchBy(host: String): Long = http?.lastRequestFrom(host) ?: Long.MIN_VALUE
    override fun twinOf(device: Device): Renderer? = engine.twinOf(device)
    override fun lost(output: Output, reason: String) = engine.onFailed(output, java.io.IOException(reason))
    override fun ended(output: Output, reason: String) = engine.onEnded(output, reason)
    override fun volumeReported(output: Output) = engine.onVolume(output)
    override fun needsPin(output: Output, waiting: Boolean) = engine.onNeedsPin(output, waiting)
    override val song get() = app.song
    override fun run(block: suspend () -> Unit) { scope.launch { block() } }

    override fun startRemoteControl() {
        synchronized(gate) {
            if (remote != null || closed) return
            remote = runCatching {
                RemoteControl(
                    find = { from, id -> outputs.values.filterIsInstance<AirPlayOutput>().firstOrNull { it.remoteId == id && it.remoteAddress() == from } },
                    act = { o, action: RemoteAction, v -> engine.onRemote(o, action, v, app::media) }, volumeOf = { it.link.value },
                ).also { it.announce(ctx, app.airPlayId) }
            }.onFailure { Log.w(TAG, "AirPlay remote control", it) }.getOrNull()
        }
    }

    /** For the tests: where a speaker sends its buttons. */
    internal val remotePort get() = remote?.port ?: 0

    fun networkChanged() {
        localIpAddress(ctx)?.let { ip = it }
        hostIps.clear()
    }

    /** Creates the right output and connects it in the background, once the connection before it to that address has ended. */
    fun add(id: String, d: Device, volume: Int, delayMs: Int, interactive: Boolean): Output {
        val o = when (d.protocol) {
            Protocol.AIRPLAY, Protocol.AIRPLAY2 -> AirPlayOutput(d, interactive)
            Protocol.CAST -> CastOutput(d)
            Protocol.SONOS -> SonosOutput(d)
            Protocol.HEOS -> HeosOutput(d)
            Protocol.DLNA -> DlnaOutput(d)
            Protocol.RECEIVER -> if (d.txt["live"] == "1") LiveOutput(d) else AriaCastOutput(d)
            Protocol.ARIACAST -> AriaCastOutput(d)
            Protocol.LIVE -> LiveOutput(d)
        }
        o.link.remember(volume)
        o.setDelayMs(delayMs)
        outputs[id] = o
        val before = synchronized(leavingNow) { leavingNow[d.host] }
        scope.launch {
            if (before != null) withTimeoutOrNull(4_000) { before.await() }
            val error = o.run(this@NetworkSession)
            if (outputs[id] !== o) return@launch
            if (error == null) engine.onPlaying(o) else engine.onFailed(o, error)
        }
        return o
    }

    /**
     * Stops playing there. Done when the speaker is free again.
     * @param tell false: it's unreachable, only the connection is closed
     */
    fun remove(id: String, tell: Boolean = true): Deferred<Unit> = outputs.remove(id)?.let { leave(it, tell) } ?: CompletableDeferred(Unit)

    private fun leave(o: Output, tell: Boolean): Deferred<Unit> {
        o.cancel()
        val host = o.device.host
        val gone = scope.async { o.shutdown(tell) }
        synchronized(leavingNow) {
            val before = leavingNow[host]
            val all = if (before == null) gone else scope.async { before.await(); gone.await() }
            leavingNow[host] = all
            all.invokeOnCompletion { synchronized(leavingNow) { if (leavingNow[host] === all) leavingNow.remove(host) } }
        }
        return gone
    }

    /** Called on the capture thread for every block of equalised PCM. */
    fun onPcm(pcm: ShortArray, len: Int, bytes: ByteArray) {
        if (closed) return
        http?.let { h ->
            h.writeWav(bytes, len * 2)
            aac?.let { runCatching { it.encode(bytes, len * 2) } }
        }
        clock?.write(pcm, len)
        for (o in outputs.values) o.onPcm(pcm, len)
    }

    private var told: List<Deferred<Unit>> = emptyList()

    /** Every speaker starts being told to stop. Returns at once; [dispose] follows. */
    fun close() {
        synchronized(gate) {
            if (closed) return
            closed = true
            songs?.cancel()
            told = outputs.keys.toList().map { remove(it) }
        }
    }

    suspend fun dispose() {
        close()
        withTimeoutOrNull(3_000) { told.awaitAll() } // receivers get a moment to take TEARDOWN / Stop
        synchronized(gate) {
            http?.stop()
            aac?.release()
            clock?.stop()
            remote?.close()
        }
    }

    companion object {
        private const val TAG = "SoundBeam"

        /**
         * The speakers still being told to stop, by address, whichever session it was: the next connection to one waits its turn.
         * A "stop" that arrives after the new "play" silences a speaker that looks as if it plays.
         */
        private val leavingNow = HashMap<String, Deferred<Unit>>()
    }
}
