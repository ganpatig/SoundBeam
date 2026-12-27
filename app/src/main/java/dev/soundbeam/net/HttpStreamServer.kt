package dev.soundbeam.net

import android.os.SystemClock
import dev.soundbeam.audio.BITS
import dev.soundbeam.audio.CHANNELS
import dev.soundbeam.audio.SAMPLE_RATE
import dev.soundbeam.audio.Wav
import java.io.IOException
import java.io.OutputStream
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread

/**
 * Serves the live capture over HTTP:
 *  - /stream.wav  endless PCM WAV (DLNA renderers, VLC)
 *  - /stream.aac  ADTS AAC with optional ICY metadata (Chromecast, Sonos, HEOS)
 *  - /artwork.jpg current cover art
 * All of it behind the session's secret key: /KEY/stream.wav and so on.
 * A client first gets the last few seconds at once, so a speaker starts with its buffer full instead of stopping to fill
 * it (a Chromecast otherwise plays a second and then buffers for twenty).
 * Each client can be held back by a per-receiver delay so different systems line up.
 */
class HttpStreamServer(
    /** The session's secret part of every address ([dev.soundbeam.core.StreamEnv.streamKey]). */
    private val key: String,
    private val preferredPort: Int = 8765,
    private val delayForHost: (String) -> Int,
    private val icyTitle: () -> String,
    private val artwork: () -> ByteArray?,
) {
    private enum class Kind { WAV, AAC }

    private class Chunk(val at: Long, val data: ByteArray)

    private class Client(val kind: Kind, val host: String) {
        val queue = ArrayBlockingQueue<Chunk>(2400) // ~14 s of small capture blocks
    }

    private val clients = CopyOnWriteArrayList<Client>()
    private val connections = java.util.concurrent.atomic.AtomicInteger(0)

    /** The last [HEAD_START_MS] of each stream. */
    private val recent = mapOf(Kind.WAV to ArrayDeque<Chunk>(), Kind.AAC to ArrayDeque<Chunk>())
    private val recentBytes = HashMap<Kind, Int>()
    private val lastRequest = java.util.concurrent.ConcurrentHashMap<String, Long>()
    private var server: ServerSocket? = null
    @Volatile private var running = false
    /** How long a whole request may take (ms). */
    internal var requestWithin = 10_000

    fun start(): Int {
        val s = try { ServerSocket(preferredPort) } catch (e: IOException) { ServerSocket(0) }
        server = s
        running = true
        thread(isDaemon = true, name = "soundbeam-http-accept") {
            while (running) {
                try {
                    val sock = s.accept()
                    // More than every speaker of a house at once, twice over (some ask for the stream two or three times)
                    if (connections.incrementAndGet() > 48) {
                        connections.decrementAndGet()
                        runCatching { sock.close() }
                        continue
                    }
                    thread(isDaemon = true, name = "soundbeam-http-client") { try { handle(sock) } finally { connections.decrementAndGet() } }
                } catch (e: IOException) {
                    if (!running) break
                }
            }
        }
        return s.localPort
    }

    fun hasClients() = clients.isNotEmpty()

    /** When [host] last asked for anything ([SystemClock.elapsedRealtime]), or [Long.MIN_VALUE] if it never did. */
    fun lastRequestFrom(host: String): Long = lastRequest[host] ?: Long.MIN_VALUE

    fun writeWav(pcm: ByteArray, len: Int) = push(Kind.WAV, pcm.copyOf(len))

    fun writeAac(frame: ByteArray) = push(Kind.AAC, frame)

    private fun push(kind: Kind, data: ByteArray) {
        val chunk = Chunk(SystemClock.elapsedRealtime(), data)
        val limit = if (kind == Kind.WAV) WAV_HEAD_BYTES else AAC_HEAD_FRAMES
        synchronized(recent) {
            val q = recent.getValue(kind)
            q.addLast(chunk)
            var size = (recentBytes[kind] ?: 0) + if (kind == Kind.WAV) data.size else 1
            while (size > limit && q.size > 1) size -= q.removeFirst().let { if (kind == Kind.WAV) it.data.size else 1 }
            recentBytes[kind] = size
            send(kind, chunk)
        }
    }

    private fun send(kind: Kind, chunk: Chunk) {
        for (c in clients) {
            if (c.kind != kind) continue
            if (!c.queue.offer(chunk)) {
                c.queue.poll() // slow client: drop the oldest chunk, keep the stream live
                c.queue.offer(chunk)
            }
        }
    }

    fun stop() {
        running = false
        try { server?.close() } catch (_: IOException) {}
        server = null
        clients.clear()
    }

    private fun handle(sock: Socket) {
        try {
            sock.tcpNoDelay = true
            sock.soTimeout = requestWithin // a request is sent at once; nothing more is read after it
            val until = System.nanoTime() + requestWithin * 1_000_000L
            val input = java.io.BufferedInputStream(sock.getInputStream())
            val requestLine = readLine(input, until) ?: return
            val headers = HashMap<String, String>()
            while (true) {
                if (headers.size > 64) return
                val line = readLine(input, until) ?: break
                if (line.isEmpty()) break
                val i = line.indexOf(':')
                if (i > 0) headers[line.substring(0, i).trim().lowercase()] = line.substring(i + 1).trim()
            }
            val parts = requestLine.split(" ")
            val method = parts.getOrNull(0) ?: return
            val asked = parts.getOrNull(1)?.substringBefore('?').orEmpty()
            // Only those who got the address from this phone: anything else gets "not found"
            val path = if (asked.startsWith("/$key/")) asked.removePrefix("/$key") else ""
            val out = sock.getOutputStream()
            val host = sock.inetAddress.hostAddress ?: ""
            lastRequest[host] = SystemClock.elapsedRealtime()

            when (path) {
                "/stream.wav" -> stream(sock, out, method, host, Kind.WAV, false)
                "/stream.aac" -> stream(sock, out, method, host, Kind.AAC, headers["icy-metadata"] == "1")
                "/artwork.jpg" -> {
                    val art = artwork()
                    if (art == null) {
                        out.write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".toByteArray())
                    } else {
                        out.write(
                            ("HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: ${art.size}\r\n" +
                                "Cache-Control: no-cache\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n").toByteArray(),
                        )
                        if (method != "HEAD") out.write(art)
                    }
                    out.flush()
                }
                else -> {
                    out.write("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n".toByteArray())
                    out.flush()
                }
            }
        } catch (_: IOException) {
        } finally {
            try { sock.close() } catch (_: IOException) {}
        }
    }

    /** One line of a request, at most 8 KB; null at the end. One that trickles in only keeps a connection busy. */
    private fun readLine(s: java.io.InputStream, until: Long): String? {
        val b = StringBuilder()
        while (b.length < 8192) {
            val c = s.read()
            if (System.nanoTime() > until) throw IOException("request too slow")
            if (c < 0) return if (b.isEmpty()) null else b.toString()
            if (c == '\n'.code) return b.toString().trimEnd('\r')
            b.append(c.toChar())
        }
        throw IOException("line too long")
    }

    private fun stream(sock: Socket, out: OutputStream, method: String, host: String, kind: Kind, icy: Boolean) {
        val mime = if (kind == Kind.WAV) "audio/wav" else "audio/aac"
        val sb = StringBuilder()
        sb.append(if (icy) "HTTP/1.0 200 OK\r\n" else "HTTP/1.1 200 OK\r\n")
        sb.append("Content-Type: $mime\r\n")
        sb.append("Cache-Control: no-cache\r\n")
        sb.append("Accept-Ranges: none\r\n")
        // Chromecasts play the stream from a web page (Google's media player); let it read the audio whatever it asks
        sb.append("Access-Control-Allow-Origin: *\r\n")
        sb.append("transferMode.dlna.org: Streaming\r\n")
        sb.append("contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000\r\n")
        if (icy) {
            sb.append("icy-name: SoundBeam\r\n")
            sb.append("icy-metaint: $META_INT\r\n")
        }
        sb.append("Connection: close\r\n\r\n")
        out.write(sb.toString().toByteArray())
        if (method == "HEAD") {
            out.flush()
            return
        }
        if (kind == Kind.WAV) out.write(Wav.header(SAMPLE_RATE, CHANNELS, BITS, Wav.UNKNOWN_LENGTH))
        out.flush()

        val client = Client(kind, host)
        // The sound so far goes out first, then what comes; no chunk is missed or sent twice in between.
        var covered = 0
        synchronized(recent) {
            recent.getValue(kind).forEach { c ->
                client.queue.offer(c)
                covered += c.data.size
            }
            clients.add(client)
        }
        // If playing just started, silence makes up the rest of the head start (the AAC stream starts with its own)
        if (kind == Kind.WAV && covered < WAV_HEAD_BYTES) runCatching { out.write(ByteArray((WAV_HEAD_BYTES - covered) / 4 * 4)) }
        try {
            var untilMeta = META_INT
            var lastTitle: String? = null
            while (running && !sock.isClosed) {
                val chunk = client.queue.poll(1, TimeUnit.SECONDS) ?: continue
                val wait = chunk.at + delayForHost(host) - SystemClock.elapsedRealtime()
                if (wait > 0) Thread.sleep(minOf(wait, 10_000))
                if (!icy) {
                    out.write(chunk.data)
                    continue
                }
                var off = 0
                while (off < chunk.data.size) {
                    val n = minOf(untilMeta, chunk.data.size - off)
                    out.write(chunk.data, off, n)
                    off += n
                    untilMeta -= n
                    if (untilMeta == 0) {
                        val title = icyTitle()
                        if (title != lastTitle) {
                            lastTitle = title
                            val text = "StreamTitle='${title.replace("'", "’")}';".toByteArray()
                            val blocks = minOf(255, (text.size + 15) / 16)
                            val block = ByteArray(1 + blocks * 16)
                            block[0] = blocks.toByte()
                            System.arraycopy(text, 0, block, 1, minOf(text.size, blocks * 16))
                            out.write(block)
                        } else {
                            out.write(0)
                        }
                        untilMeta = META_INT
                    }
                }
            }
        } catch (_: IOException) {
        } catch (_: InterruptedException) {
        } finally {
            clients.remove(client)
        }
    }

    companion object {
        private const val META_INT = 8192

        /** How much of the sound so far a speaker gets at once when it connects. */
        const val HEAD_START_MS = 5000
        private const val WAV_HEAD_BYTES = HEAD_START_MS / 1000 * SAMPLE_RATE * CHANNELS * 2
        private const val AAC_HEAD_FRAMES = HEAD_START_MS * SAMPLE_RATE / 1000 / 1024
    }
}
