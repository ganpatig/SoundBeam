package dev.soundbeam.live

import org.json.JSONObject
import java.io.Closeable
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException
import java.nio.ByteBuffer
import java.nio.ByteOrder

/**
 * "SoundBeam Live": a deliberately minimal low-latency protocol for Watch Together.
 *
 * Raw 16-bit PCM in small UDP packets (up to 256 frames, about 5 ms), no codec, no TCP, no retransmission.
 * The receiver keeps only what the network needs in reserve ([LiveBuffer], about 20 ms), versus the 1–3 s
 * of AirPlay, Cast or DLNA.
 *
 * Packet: "SBL1" | type:u8 | channels:u8 | frames:u16 | seq:u32 | sampleRate:u32 | payload
 *   type 0 = audio (payload = interleaved s16le), 1 = info (payload = UTF-8 sender name), 2 = stop,
 *   3 = metadata (payload = UTF-8 JSON), 4 = due (payload = ms as UTF-8 digits, since 1.0.1). Unknown types are ignored.
 * Discovery: sender broadcasts "SBL1?" to UDP [DISCOVERY_PORT]; receivers answer with JSON
 *   {"name": "...", "port": 12890, "kind": "phone" | "receiver"}.
 */
object LiveProtocol {
    const val AUDIO_PORT = 12890
    const val DISCOVERY_PORT = 12891
    const val FRAMES_PER_PACKET = 256
    const val HEADER = 16
    const val TYPE_AUDIO = 0
    const val TYPE_INFO = 1
    const val TYPE_STOP = 2
    /** JSON now-playing info (title, artist, album, artworkUrl) for receivers with a screen. */
    const val TYPE_META = 3
    /**
     * How long after the sound being sent now its picture shows (ms). A player waits with the picture for its own device's
     * output, which is a lot with Bluetooth headphones: that much time the listener has.
     */
    const val TYPE_DUE = 4
    private val MAGIC = byteArrayOf('S'.code.toByte(), 'B'.code.toByte(), 'L'.code.toByte(), '1'.code.toByte())
    val PROBE = "SBL1?".toByteArray()
    private val RATES = 8_000..192_000

    class Packet(val type: Int, val seq: Long, val sampleRate: Int, val channels: Int, val pcm: ShortArray, val text: String?)

    fun encode(type: Int, seq: Long, sampleRate: Int, channels: Int, pcm: ShortArray?, off: Int, frames: Int, gain: Float = 1f, text: String? = null): ByteArray {
        val payload = when {
            pcm != null -> frames * channels * 2
            text != null -> text.toByteArray().size
            else -> 0
        }
        val bb = ByteBuffer.allocate(HEADER + payload)
        bb.order(ByteOrder.BIG_ENDIAN)
        bb.put(MAGIC)
        bb.put(type.toByte())
        bb.put(channels.toByte())
        bb.putShort(frames.toShort())
        bb.putInt(seq.toInt())
        bb.putInt(sampleRate)
        if (pcm != null) {
            bb.order(ByteOrder.LITTLE_ENDIAN)
            for (i in 0 until frames * channels) {
                val s = pcm[off + i]
                bb.putShort(if (gain == 1f) s else (s * gain).toInt().coerceIn(-32768, 32767).toShort())
            }
        } else if (text != null) {
            bb.put(text.toByteArray())
        }
        return bb.array()
    }

    fun decode(data: ByteArray, len: Int): Packet? {
        if (len < HEADER) return null
        for (i in 0 until 4) if (data[i] != MAGIC[i]) return null
        val bb = ByteBuffer.wrap(data, 0, len).order(ByteOrder.BIG_ENDIAN)
        bb.position(4)
        val type = bb.get().toInt() and 0xFF
        val channels = (bb.get().toInt() and 0xFF).coerceIn(1, 2)
        val frames = bb.short.toInt() and 0xFFFF
        val seq = bb.int.toLong() and 0xFFFFFFFFL
        val rate = bb.int
        return when (type) {
            TYPE_AUDIO -> {
                val n = minOf(frames * channels, (len - HEADER) / 2)
                if (rate !in RATES || n == 0) return null // anyone on the Wi-Fi can send one: nothing could play it
                val pcm = ShortArray(n)
                bb.order(ByteOrder.LITTLE_ENDIAN)
                for (i in 0 until n) pcm[i] = bb.short
                Packet(type, seq, rate, channels, pcm, null)
            }
            TYPE_INFO, TYPE_META, TYPE_DUE -> Packet(type, seq, rate, channels, ShortArray(0), String(data, HEADER, len - HEADER))
            else -> Packet(type, seq, rate, channels, ShortArray(0), null)
        }
    }

    /** Broadcast addresses of every active IPv4 interface (Wi-Fi, hotspot, Ethernet). */
    fun broadcastAddresses(): List<InetAddress> {
        val out = LinkedHashSet<InetAddress>()
        runCatching {
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()
                .filter { runCatching { it.isUp && !it.isLoopback }.getOrDefault(false) }
                .forEach { nif -> nif.interfaceAddresses.mapNotNull { it.broadcast }.forEach { out += it } }
        }
        out += InetAddress.getByName("255.255.255.255")
        return out.toList()
    }

    private val NOT_LAN = listOf("rmnet", "ccmni", "v4-", "dummy", "tun", "ppp", "pdp", "ipsec", "wg")

    /**
     * Whether [a] is on a Wi-Fi, hotspot or cable network this device is on. Friends' phones and TVs are, so nobody else
     * (on the internet, or on the mobile network) gets an answer, the device's name, or to play something here.
     */
    fun isNearby(a: InetAddress): Boolean {
        if (a.isLoopbackAddress) return true
        val ip = a.address
        if (ip.size != 4) return false
        fun bits(b: ByteArray) = b.fold(0) { v, x -> (v shl 8) or (x.toInt() and 0xFF) }
        return runCatching {
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()
                .filter { n -> runCatching { n.isUp && !n.isLoopback }.getOrDefault(false) && NOT_LAN.none { n.name.startsWith(it) } }
                .flatMap { it.interfaceAddresses }
                .any { ia ->
                    val own = ia.address.address
                    val prefix = ia.networkPrefixLength.toInt()
                    own.size == 4 && prefix in 8..32 && (bits(own) xor bits(ip)) and (-1 shl (32 - prefix)) == 0
                }
        }.getOrDefault(false)
    }

    data class Found(val name: String, val host: String, val port: Int, val kind: String = "phone")

    /** Finds the phones that listen (Watch together) on the same Wi-Fi or hotspot. */
    fun discover(timeoutMs: Int = 1500): List<Found> {
        val found = LinkedHashMap<String, Found>()
        DatagramSocket().use { s ->
            s.broadcast = true
            s.soTimeout = 200
            repeat(2) {
                broadcastAddresses().forEach { a -> runCatching { s.send(DatagramPacket(PROBE, PROBE.size, a, DISCOVERY_PORT)) } }
            }
            val end = System.currentTimeMillis() + timeoutMs
            val buf = ByteArray(1024)
            while (System.currentTimeMillis() < end) {
                try {
                    val p = DatagramPacket(buf, buf.size)
                    s.receive(p)
                    val j = runCatching { JSONObject(String(p.data, 0, p.length)) }.getOrNull() ?: continue
                    val host = p.address.hostAddress ?: continue
                    found[host] = Found(j.optString("name", "Phone"), host, j.optInt("port", AUDIO_PORT), j.optString("kind", "phone"))
                } catch (_: SocketTimeoutException) {
                }
            }
        }
        return found.values.toList()
    }
}

/** Sends live PCM to one listening phone. Pure JVM, so it can be tested without a device. */
class LiveSender(host: String, private val port: Int, private val senderName: String, private val sampleRate: Int, private val channels: Int) : Closeable {
    private val address = InetAddress.getByName(host)
    private val socket = DatagramSocket().apply { runCatching { trafficClass = 0xA0 } } // Wi-Fi's queue for video goes ahead of downloads
    private var seq = 0L
    private val pending = ShortArray(LiveProtocol.FRAMES_PER_PACKET * channels)
    private var pendingFrames = 0
    @Volatile var gain = 1f

    /** Accepts any number of frames; emits a packet every [LiveProtocol.FRAMES_PER_PACKET] frames. */
    fun send(pcm: ShortArray, len: Int) {
        var off = 0
        while (off < len) {
            val n = minOf(len - off, (LiveProtocol.FRAMES_PER_PACKET - pendingFrames) * channels)
            System.arraycopy(pcm, off, pending, pendingFrames * channels, n)
            pendingFrames += n / channels
            off += n
            if (pendingFrames == LiveProtocol.FRAMES_PER_PACKET) {
                val p = LiveProtocol.encode(
                    LiveProtocol.TYPE_AUDIO, seq++, sampleRate, channels, pending, 0, LiveProtocol.FRAMES_PER_PACKET, gain,
                )
                runCatching { socket.send(DatagramPacket(p, p.size, address, port)) }
                pendingFrames = 0
            }
        }
    }

    fun sendInfo() {
        val p = LiveProtocol.encode(LiveProtocol.TYPE_INFO, seq, sampleRate, channels, null, 0, 0, text = senderName)
        runCatching { socket.send(DatagramPacket(p, p.size, address, port)) }
    }

    fun sendMeta(json: String) {
        val p = LiveProtocol.encode(LiveProtocol.TYPE_META, seq, sampleRate, channels, null, 0, 0, text = json)
        runCatching { socket.send(DatagramPacket(p, p.size, address, port)) }
    }

    fun sendDue(ms: Int) {
        val p = LiveProtocol.encode(LiveProtocol.TYPE_DUE, seq, sampleRate, channels, null, 0, 0, text = "$ms")
        runCatching { socket.send(DatagramPacket(p, p.size, address, port)) }
    }

    fun sendStop() {
        val p = LiveProtocol.encode(LiveProtocol.TYPE_STOP, seq, sampleRate, channels, null, 0, 0)
        repeat(3) { runCatching { socket.send(DatagramPacket(p, p.size, address, port)) } }
    }

    override fun close() = socket.close()
}
