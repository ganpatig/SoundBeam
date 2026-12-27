package dev.soundbeam

import dev.soundbeam.core.Device
import dev.soundbeam.core.Protocol
import java.io.Closeable
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.Locale
import java.util.concurrent.ConcurrentLinkedQueue
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread
import kotlin.math.abs
import kotlin.math.roundToInt

/** Seconds, never going back. */
fun clock() = System.nanoTime() / 1e9

/** Waits until it's so, or fails saying what never happened. */
fun until(what: String, seconds: Double = 8.0, so: () -> Boolean) {
    val end = clock() + seconds
    while (!so()) {
        if (clock() > end) throw AssertionError("after $seconds s still not: $what")
        Thread.sleep(5)
    }
}

/**
 * An AirPlay speaker inside the test: it speaks AirPlay 1 over real sockets, counts and measures the sound that reaches it,
 * and, like a Sonos Move 2, answers every volume it's sent by saying it back over the remote control channel. The same as
 * PretendSpeaker.cs for Windows. Used on a computer and on a phone.
 *
 * @param number each has an address of its own, 127.0.0.(number + 1), as speakers in a home do
 */
class PretendSpeaker(val name: String, number: Int) : Closeable {
    private val address = InetAddress.getByAddress(byteArrayOf(127, 0, 0, (number + 1).toByte()))
    private val listener = ServerSocket(0, 50, address)
    private val sound = DatagramSocket(0, address)
    private val control = DatagramSocket(0, address)
    private val open = ConcurrentLinkedQueue<Socket>()
    private val later = Executors.newScheduledThreadPool(2) { Thread(it, "pretend-speaker").apply { isDaemon = true } }
    @Volatile private var remoteId = ""
    /** The connection it plays for: when that ends, so does the music. */
    @Volatile private var playsFor: Socket? = null
    /** The connection that was last told to stop. */
    @Volatile private var goodbye: Socket? = null
    @Volatile private var closed = false

    /** Says each volume back this many ms after getting it (null: never). */
    @Volatile var echo: Long? = 120
    /** Takes this long over every request. */
    @Volatile var slowMs = 0L
    /** Takes this long to stop once it's told to. */
    @Volatile var stopMs = 0L
    @Volatile var refuses = false
    /** Its volume (0-100), and every volume it was sent. */
    @Volatile var volume = -1
    val sent = CopyOnWriteArrayList<Int>()
    /** When the first and the latest sound arrived ([clock]). */
    @Volatile var firstSound = Double.NaN
    @Volatile var lastSound = Double.NaN
    /** The loudest sample of the latest packet (0 to 32768), and the loudest since it was last set to 0. */
    @Volatile var level = 0
    @Volatile var loudest = 0
    /** Connections that began while another still played: some speakers refuse that, others fall silent. */
    val overlaps = AtomicInteger()
    val sessions = AtomicInteger()
    val packets = AtomicInteger()
    @Volatile var playing = false
    @Volatile var remotePort: () -> Int = { 0 }
    /** The name under which it looks for the phone when its buttons are pressed. */
    @Volatile var dacpId = ""

    init {
        thread(isDaemon = true, name = "pretend-speaker") { accept() }
        thread(isDaemon = true, name = "pretend-speaker-sound") { hear() }
    }

    val device get() = Device("airplay:$name", name, Protocol.AIRPLAY, address.hostAddress!!, listener.localPort)

    private fun accept() {
        while (!closed) {
            val c = try { listener.accept() } catch (_: Exception) { return }
            c.tcpNoDelay = true
            open += c
            thread(isDaemon = true, name = "pretend-speaker-talk") {
                try { serve(c) } catch (_: Exception) { } finally {
                    if (playsFor === c) playing = false
                    runCatching { c.close() }
                }
            }
        }
    }

    private fun hear() {
        val buf = ByteArray(2048)
        while (!closed) {
            val p = DatagramPacket(buf, buf.size)
            try { sound.receive(p) } catch (_: Exception) { return }
            val now = clock()
            if (firstSound.isNaN()) firstSound = now
            lastSound = now
            var most = 0
            // 12 bytes RTP header, then an uncompressed Apple Lossless frame whose samples start at bit 23
            var i = 12 + 2
            while (i + 2 < p.length - 1) {
                val s = ((buf[i].toInt() and 1) shl 15 or ((buf[i + 1].toInt() and 0xFF) shl 7) or ((buf[i + 2].toInt() and 0xFF) shr 1)).toShort()
                most = maxOf(most, abs(s.toInt()))
                i += 2
            }
            level = most
            loudest = maxOf(loudest, most)
            packets.incrementAndGet()
        }
    }

    /**
     * Whether it plays for another connection than [c]. One that was closed without a word just before doesn't count: on a busy
     * computer, the thread that notices only hasn't had its turn yet.
     */
    private fun stillPlaysFor(c: Socket): Boolean {
        val old = playsFor
        if (!playing || old == null || old === c) return false
        val end = clock() + 0.25
        while (clock() < end) {
            if (!playing || playsFor !== old) return goodbye === old
            Thread.sleep(1)
        }
        return true
    }

    private fun serve(c: Socket) {
        val input = c.getInputStream()
        while (true) {
            val head = StringBuilder()
            while (!head.endsWith("\r\n\r\n")) {
                val b = input.read()
                if (b < 0) return
                head.append(b.toChar())
            }
            val lines = head.split("\r\n")
            fun header(n: String) = lines.firstOrNull { it.startsWith("$n:", ignoreCase = true) }?.substringAfter(':')?.trim().orEmpty()
            val body = ByteArray(header("Content-Length").toIntOrNull() ?: 0)
            var got = 0
            while (got < body.size) got += input.read(body, got, body.size - got).also { if (it < 0) return }
            header("Active-Remote").takeIf { it.isNotEmpty() }?.let { remoteId = it }
            header("DACP-ID").takeIf { it.isNotEmpty() }?.let { dacpId = it }
            if (slowMs > 0) Thread.sleep(slowMs)
            var extra = ""
            var status = 200
            when (lines[0].substringBefore(' ')) {
                "ANNOUNCE" -> if (stillPlaysFor(c)) overlaps.incrementAndGet() else if (refuses) status = 453
                "SETUP" -> extra = "Transport: RTP/AVP/UDP;unicast;mode=record;server_port=${sound.localPort};control_port=${control.localPort};timing_port=0\r\nSession: 1\r\n"
                "RECORD" -> {
                    sessions.incrementAndGet()
                    firstSound = Double.NaN
                    lastSound = Double.NaN
                    playsFor = c
                    playing = true
                }
                "SET_PARAMETER" -> String(body, Charsets.ISO_8859_1).takeIf { it.startsWith("volume:") }?.let { t ->
                    val db = t.substring(7).trim().toDouble()
                    volume = if (db <= -100) 0 else ((db + 30) / 30 * 100).roundToInt()
                    sent += volume
                    echo?.let { say(db, it) }
                }
                "TEARDOWN" -> {
                    goodbye = c
                    if (stopMs > 0) Thread.sleep(stopMs)
                    if (playsFor === c) playing = false
                }
            }
            c.getOutputStream().write("RTSP/1.0 $status OK\r\nCSeq: ${header("CSeq")}\r\n${extra}Content-Length: 0\r\n\r\n".toByteArray())
        }
    }

    /** Tells the phone a volume, as its buttons and its own app do too. */
    private fun say(db: Double, after: Long) {
        val id = remoteId
        later.schedule({
            if (!closed && (playing || after > 0)) runCatching {
                Socket().use { s ->
                    s.bind(InetSocketAddress(address, 0)) // a speaker's buttons count only from its own address
                    s.connect(InetSocketAddress("127.0.0.1", remotePort()), 2000)
                    s.soTimeout = 2000
                    s.getOutputStream().write(String.format(Locale.US, "GET /ctrl-int/1/setproperty?dmcp.device-volume=%.6f HTTP/1.1\r\nActive-Remote: %s\r\n\r\n", db, id).toByteArray())
                    s.getInputStream().read()
                }
            }
        }, after, TimeUnit.MILLISECONDS)
    }

    /** Someone presses a button on the speaker. */
    fun press(volume: Int) {
        this.volume = volume
        say(-30 + 30.0 * volume / 100, 0)
    }

    /** Its power is cut for a moment: every connection ends without a word. */
    fun drop() {
        playing = false
        for (c in open) runCatching { c.setSoLinger(true, 0); c.close() }
        open.clear()
    }

    override fun close() {
        closed = true
        runCatching { listener.close() }
        drop()
        sound.close()
        control.close()
        later.shutdownNow()
    }
}
