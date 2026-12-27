package dev.soundbeam.net

import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.DataInputStream
import java.io.IOException
import java.io.OutputStream
import java.net.InetSocketAddress
import java.security.cert.X509Certificate
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import javax.net.ssl.TrustManager
import javax.net.ssl.X509TrustManager
import kotlin.concurrent.thread

/**
 * A Chromecast turned the stream down or stopped playing it; the message says why in plain words.
 * [format]: the speaker got the stream but can't play this kind of audio, so another format may work.
 */
class CastException(message: String, val format: Boolean = false) : IOException(message)

/**
 * Google Cast v2 sender: TLS to port 8009, length-prefixed CastMessage protobufs carrying JSON.
 * Launches the Default Media Receiver, loads our live stream URL and waits until the speaker plays it.
 * Then it keeps watching, so a stream the speaker can't play, a stream that drops, and the speaker being
 * stopped or taken over by another app are each reported with the reason instead of going quiet.
 */
class CastClient(private val host: String, private val port: Int, private val log: (String) -> Unit = {}) {
    private lateinit var socket: SSLSocket
    private lateinit var out: OutputStream
    private val requestId = AtomicInteger(0)
    @Volatile private var running = false
    private val closed = AtomicBoolean(false)
    private val lock = Any()
    @Volatile private var launched = CountDownLatch(1)
    @Volatile private var gotStatus = CountDownLatch(1)

    // Guarded by lock
    private var transportId: String? = null
    private var sessionId: String? = null
    private var launchError: String? = null
    private var load: LoadWait? = null
    private var url: String? = null
    private var mediaSession = -1L
    private var watching = false
    private var status: JSONObject? = null

    private var lastShown: String? = null // read thread only
    private var volumeNow: Int? = null // guarded by lock
    private var muted = false // guarded by lock

    /** The speaker's own volume, 0-100 (0 while it's muted), from its last status; null before the first one. */
    val volume: Int? get() = synchronized(lock) { volumeNow }

    /**
     * The speaker's volume changed, whoever changed it: this phone, its own buttons, Google Home, another app or device.
     * Chromecasts tell everyone who is connected. Called on the read thread.
     */
    var onVolume: ((Int) -> Unit)? = null

    /** What the app running on the speaker says it does ("Casting: a song", "YouTube Music"), or null if none runs. */
    val doing: String?
        get() {
            val app = synchronized(lock) { status }?.optJSONArray("applications")?.optJSONObject(0)
            if (app == null || app.optBoolean("isIdleScreen")) return null
            return app.optString("statusText").ifEmpty { app.optString("displayName") }.ifEmpty { null }
        }

    /** Logs every message from the speaker except heartbeats (for diagnosing). */
    @Volatile var verbose = false

    /**
     * Called once when the speaker stops playing the stream without [stop]/[close]: the reason, and whether
     * the speaker itself ended it (stopped there, or another app took it over) rather than dropping out.
     */
    var onClosed: ((String, Boolean) -> Unit)? = null

    private class LoadWait(val requestId: Int) {
        val done = CountDownLatch(1)
        @Volatile var problem: String? = null
        @Volatile var format = false
        @Volatile var lastState: String? = null

        @Synchronized
        fun finish(problem: String?, format: Boolean = false) {
            if (done.count == 0L) return
            this.problem = problem
            this.format = format
            done.countDown()
        }
    }

    fun connect() {
        // Cast devices present self-signed certificates; trust is established by being on the LAN.
        val trustAll = arrayOf<TrustManager>(object : X509TrustManager {
            override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
            override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
            override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
        })
        val ctx = SSLContext.getInstance("TLS")
        ctx.init(null, trustAll, java.security.SecureRandom())
        val raw = java.net.Socket()
        try {
            raw.connect(InetSocketAddress(host, port), 5000)
            // Heartbeats flow every 5 s; 20 s of silence means the Chromecast is gone (Wi-Fi lost). Also bounds the handshake.
            raw.soTimeout = 20_000
            socket = ctx.socketFactory.createSocket(raw, host, port, true) as SSLSocket
            socket.soTimeout = 20_000
            socket.startHandshake()
            out = socket.getOutputStream()
        } catch (e: Exception) {
            runCatching { raw.close() }
            throw e
        }
        running = true
        thread(isDaemon = true, name = "cast-read") { readLoop() }
        thread(isDaemon = true, name = "cast-heartbeat") {
            while (running) {
                try { Thread.sleep(5000) } catch (_: InterruptedException) { break }
                if (!running) break
                runCatching { send(NS_HEARTBEAT, RECEIVER, JSONObject().put("type", "PING")) }
            }
        }
        send(NS_CONNECTION, RECEIVER, connectMessage())
    }

    /** Asks the speaker what it is doing (volume, the app it runs). Changes nothing and plays nothing. */
    fun getStatus(timeoutMs: Long): JSONObject? {
        val latch = CountDownLatch(1)
        gotStatus = latch
        send(NS_RECEIVER, RECEIVER, JSONObject().put("type", "GET_STATUS").put("requestId", requestId.incrementAndGet()))
        if (!latch.await(timeoutMs, TimeUnit.MILLISECONDS)) return null
        return synchronized(lock) { status }
    }

    /**
     * Starts the Default Media Receiver if needed and has it play [url]; returns once the speaker plays it.
     * Throws [CastException] with the speaker's reason when it can't.
     */
    fun load(url: String, contentType: String, title: String, artist: String?, imageUrl: String?) {
        val tid = launch()
        send(NS_CONNECTION, tid, connectMessage())
        val metadata = JSONObject()
            .put("metadataType", 3) // MusicTrackMediaMetadata
            .put("title", title)
        artist?.let { metadata.put("artist", it) }
        imageUrl?.let { metadata.put("images", JSONArray().put(JSONObject().put("url", it))) }
        val media = JSONObject()
            .put("contentId", url)
            .put("contentType", contentType)
            .put("streamType", "LIVE")
            .put("metadata", metadata)
        val wait = LoadWait(requestId.incrementAndGet())
        synchronized(lock) {
            load = wait
            this.url = url
            mediaSession = -1
            watching = false
        }
        try {
            send(NS_MEDIA, tid, JSONObject().put("type", "LOAD").put("requestId", wait.requestId).put("media", media).put("autoplay", true))
            if (!wait.done.await(loadTimeoutMs, TimeUnit.MILLISECONDS)) {
                wait.finish(
                    when (val s = wait.lastState) {
                        null -> "the speaker didn't answer the request to play"
                        "BUFFERING" -> "the speaker was still waiting for the audio after ${loadTimeoutMs / 1000} s"
                        else -> "the speaker's player stayed $s instead of playing"
                    },
                )
            }
        } finally {
            synchronized(lock) {
                load = null
                watching = wait.problem == null
            }
        }
        wait.problem?.let { throw CastException(it, wait.format) }
    }

    fun setVolume(percent: Int) {
        // Turning a muted speaker up does nothing until its mute is off
        if (percent > 0 && synchronized(lock) { muted }) sendVolume(JSONObject().put("muted", false))
        sendVolume(JSONObject().put("level", percent.coerceIn(0, 100) / 100.0))
    }

    private fun sendVolume(v: JSONObject) =
        send(NS_RECEIVER, RECEIVER, JSONObject().put("type", "SET_VOLUME").put("requestId", requestId.incrementAndGet()).put("volume", v))

    /** Closes the connection without telling the Chromecast to stop (it is unreachable, or being reconnected). */
    fun close() {
        running = false
        runCatching { socket.close() }
    }

    /** Ends playback on the speaker and disconnects. */
    fun stop() {
        val sid = synchronized(lock) {
            watching = false
            sessionId
        }
        running = false
        runCatching {
            sid?.let {
                send(NS_RECEIVER, RECEIVER, JSONObject().put("type", "STOP").put("sessionId", it).put("requestId", requestId.incrementAndGet()))
            }
        }
        runCatching { socket.close() }
    }

    private fun launch(): String {
        synchronized(lock) {
            transportId?.let { return it }
            launchError = null
        }
        val latch = CountDownLatch(1)
        launched = latch
        send(NS_RECEIVER, RECEIVER, JSONObject().put("type", "LAUNCH").put("appId", DEFAULT_MEDIA_RECEIVER).put("requestId", requestId.incrementAndGet()))
        val answered = latch.await(20, TimeUnit.SECONDS)
        synchronized(lock) {
            transportId?.let { return it }
            throw CastException(
                launchError ?: if (answered || !running) "the connection to the speaker dropped while its media player started"
                else "the speaker didn't start its media player",
            )
        }
    }

    private fun raise(why: String, ended: Boolean) {
        if (!closed.compareAndSet(false, true)) return
        running = false
        // Whoever stopped it or took it over may be using that same player session now: stop() must leave it alone
        if (ended) synchronized(lock) { sessionId = null }
        log("Cast: ${if (ended) "ended" else "dropped"}: $why")
        runCatching { onClosed?.invoke(why, ended) }
    }

    // ------------------------------------------------------------------------------ wire

    private fun send(namespace: String, destination: String, payload: JSONObject) {
        val f = frame(SENDER, destination, namespace, payload.toString())
        synchronized(this) {
            out.write(f)
            out.flush()
        }
    }

    private fun readLoop() {
        try {
            val din = DataInputStream(socket.getInputStream())
            while (running) {
                val len = din.readInt()
                if (len <= 0 || len > 1 shl 20) break
                val buf = ByteArray(len)
                din.readFully(buf)
                val fields = parseFields(buf)
                val ns = fields[4] ?: continue
                val payload = fields[6] ?: continue
                handle(ns, fields[2].orEmpty(), runCatching { JSONObject(payload) }.getOrNull() ?: continue)
            }
        } catch (e: Exception) {
            if (running) log("Cast: connection: ${e.message}")
        } finally {
            synchronized(lock) { load }?.finish("the connection to the speaker dropped")
            launched.countDown()
            if (running) raise("the Chromecast stopped answering", ended = false)
        }
    }

    private fun handle(ns: String, source: String, json: JSONObject) {
        val type = json.optString("type")
        if (verbose && type != "PING" && type != "PONG") log("Cast: from $source on ${ns.substringAfterLast('.')}: ${json.toString().take(400)}")
        when (type) {
            "PING" -> runCatching { send(NS_HEARTBEAT, source.ifEmpty { RECEIVER }, JSONObject().put("type", "PONG")) }
            "PONG" -> {}
            "RECEIVER_STATUS" -> onReceiverStatus(json)
            "LAUNCH_ERROR" -> {
                synchronized(lock) { launchError = "the speaker wouldn't start its media player (${json.optString("reason", "LAUNCH_ERROR")})" }
                log("Cast: $json")
                launched.countDown()
            }
            "CLOSE" -> {
                val ours = synchronized(lock) { (source == transportId).also { if (it) transportId = null } }
                if (ours) {
                    log("Cast: the media player closed the connection")
                    onEnded("the speaker's media player closed", ended = true)
                }
            }
            "MEDIA_STATUS" -> if (ns == NS_MEDIA) onMediaStatus(json)
            "LOAD_FAILED", "LOAD_CANCELLED", "INVALID_REQUEST", "ERROR" -> if (ns == NS_MEDIA) {
                log("Cast: $json")
                val (text, format) = explain(json)
                // Later errors arrive with the media status that ends playback (IDLE, ERROR), which reports them.
                synchronized(lock) { load }?.finish(text, format)
            }
            else -> if (ns == NS_MEDIA || ns == NS_RECEIVER) log("Cast: ${json.toString().take(400)}")
        }
    }

    private fun onReceiverStatus(json: JSONObject) {
        val st = json.optJSONObject("status")
        var found = false
        var changed: Int? = null
        val lost = synchronized(lock) {
            status = st
            st?.optJSONObject("volume")?.let { v ->
                val level = v.optDouble("level", Double.NaN)
                if (!level.isNaN()) {
                    muted = v.optBoolean("muted")
                    val now = if (muted) 0 else Math.round(level.coerceIn(0.0, 1.0) * 100).toInt()
                    if (now != volumeNow) changed = now
                    volumeNow = now
                }
            }
            val apps = st?.optJSONArray("applications")
            if (apps != null) {
                for (i in 0 until apps.length()) {
                    val app = apps.optJSONObject(i) ?: continue
                    if (app.optString("appId") != DEFAULT_MEDIA_RECEIVER) continue
                    val sid = app.optString("sessionId").ifEmpty { null }
                    if (watching && sid != sessionId) continue // someone else's session of the same player
                    transportId = app.optString("transportId").ifEmpty { null }
                    sessionId = sid
                    found = true
                }
            }
            (watching && !found).also { if (it) watching = false }
        }
        gotStatus.countDown()
        changed?.let { v -> runCatching { onVolume?.invoke(v) } }
        if (found) launched.countDown()
        if (lost) onEnded("stopped on the speaker, or another app took it over", ended = true)
    }

    private fun onMediaStatus(json: JSONObject) {
        val list = json.optJSONArray("status") ?: return
        val req = json.optInt("requestId")
        for (i in 0 until list.length()) {
            val s = list.optJSONObject(i) ?: continue
            val id = s.optLong("mediaSessionId", -2)
            val state = s.optString("playerState").ifEmpty { null }
            val idle = s.optString("idleReason").ifEmpty { null }
            val content = s.optJSONObject("media")?.optString("contentId")?.ifEmpty { null }
            val (pending, ours, isWatching) = synchronized(lock) {
                val p = load
                // The answer to our LOAD names our media session. A status that shows our URL does too, unless it is an
                // ended one: on a reconnect that is the earlier session of this same stream, ending as ours starts.
                if (p != null && req == p.requestId) mediaSession = id
                else if (mediaSession < 0 && content != null && content == url && state != "IDLE") mediaSession = id
                Triple(p, id == mediaSession, watching)
            }
            if (!ours) continue
            val shown = state + (idle?.let { " ($it)" } ?: "")
            if (shown != lastShown) {
                lastShown = shown
                log("Cast: player $shown")
            }
            if (pending != null) {
                pending.lastState = state
                if (state == "PLAYING") pending.finish(null)
                // An error while starting may be the audio format (the error with its code can come after this
                // status), so let the caller try another format.
                else if (state == "IDLE" && idle != null) pending.finish(idleReason(idle), format = idle == "ERROR")
                continue
            }
            if (isWatching && state == "IDLE" && idle != null) {
                synchronized(lock) { watching = false }
                onEnded(idleReason(idle), ended = idle == "CANCELLED" || idle == "INTERRUPTED")
            }
        }
    }

    private fun onEnded(why: String, ended: Boolean) {
        val pending = synchronized(lock) { load }
        if (pending != null) {
            pending.finish(why)
            return
        }
        if (running) raise(why, ended)
    }

    companion object {
        const val DEFAULT_MEDIA_RECEIVER = "CC1AD845"
        private const val SENDER = "sender-0"
        private const val RECEIVER = "receiver-0"
        private const val NS_CONNECTION = "urn:x-cast:com.google.cast.tp.connection"
        private const val NS_HEARTBEAT = "urn:x-cast:com.google.cast.tp.heartbeat"
        private const val NS_RECEIVER = "urn:x-cast:com.google.cast.receiver"
        private const val NS_MEDIA = "urn:x-cast:com.google.cast.media"

        /** How long a speaker may take to start playing a stream it was given. */
        @Volatile var loadTimeoutMs = 20_000L

        private fun connectMessage() = JSONObject().put("type", "CONNECT").put("origin", JSONObject()).put("userAgent", "SoundBeam")

        private fun idleReason(idle: String) = when (idle) {
            "ERROR" -> "the speaker couldn't play the audio"
            "FINISHED" -> "the audio stopped reaching the speaker"
            "CANCELLED" -> "stopped on the speaker"
            "INTERRUPTED" -> "another app took over the speaker"
            else -> "the speaker stopped playing ($idle)"
        }

        /**
         * A media error from the speaker in plain words, and whether it is about the audio format (so another
         * format may work). Codes are the Web Receiver's DetailedErrorCode values.
         */
        fun explain(j: JSONObject): Pair<String, Boolean> {
            val type = j.optString("type").ifEmpty { "ERROR" }
            val code = j.optInt("detailedErrorCode")
            val reason = j.optString("reason").ifEmpty { null }
            val detail = listOfNotNull(type, reason, code.takeIf { it > 0 }?.let { "error $it" }).joinToString(", ")
            if (type == "LOAD_CANCELLED") return "another app took over the speaker ($detail)" to false
            return when {
                code == 102 || code == 104 || code == 110 -> "the speaker can't play this kind of audio ($detail)" to true
                code == 103 || code in 300..399 -> "the speaker couldn't fetch the audio ($detail)" to false
                code == 904 -> "another request interrupted it ($detail)" to false
                else -> "the speaker couldn't play the audio ($detail)" to (type == "LOAD_FAILED" || type == "ERROR")
            }
        }

        /** Encodes a CastMessage (protobuf) with a 4-byte big-endian length prefix. */
        fun frame(source: String, destination: String, namespace: String, payload: String): ByteArray {
            val msg = ByteArrayOutputStream()
            fun varint(v: Long) {
                var x = v
                while (x and 0x7FL.inv() != 0L) { msg.write(((x and 0x7F) or 0x80).toInt()); x = x ushr 7 }
                msg.write(x.toInt())
            }
            fun field(n: Int, s: String) {
                val b = s.toByteArray()
                varint(((n shl 3) or 2).toLong()); varint(b.size.toLong()); msg.write(b)
            }
            varint((1 shl 3).toLong()); varint(0) // protocol_version = CASTV2_1_0
            field(2, source)
            field(3, destination)
            field(4, namespace)
            varint((5 shl 3).toLong()); varint(0) // payload_type = STRING
            field(6, payload)
            val body = msg.toByteArray()
            val len = body.size
            return byteArrayOf((len shr 24).toByte(), (len shr 16).toByte(), (len shr 8).toByte(), len.toByte()) + body
        }

        /** Extracts length-delimited string fields from a CastMessage. */
        fun parseFields(b: ByteArray): Map<Int, String> {
            val m = HashMap<Int, String>()
            var p = 0
            fun varint(): Long {
                var shift = 0
                var r = 0L
                while (p < b.size) {
                    val x = b[p++].toInt() and 0xFF
                    r = r or ((x and 0x7F).toLong() shl shift)
                    if (x and 0x80 == 0) break
                    shift += 7
                }
                return r
            }
            while (p < b.size) {
                val key = varint().toInt()
                val field = key ushr 3
                when (key and 7) {
                    0 -> varint()
                    2 -> {
                        val len = varint().toInt()
                        if (p + len > b.size) break
                        m[field] = String(b, p, len)
                        p += len
                    }
                    else -> break
                }
            }
            return m
        }
    }
}
