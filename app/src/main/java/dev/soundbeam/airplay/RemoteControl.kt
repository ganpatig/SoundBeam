package dev.soundbeam.airplay

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.util.Log
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.io.InputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread
import kotlin.math.roundToInt

/** What an AirPlay speaker asks of this phone when someone uses its buttons, its remote or its own app. */
enum class RemoteAction { VOLUME_UP, VOLUME_DOWN, SET_VOLUME, TOGGLE_MUTE, PLAY_PAUSE, PLAY, PAUSE, STOP, NEXT, PREVIOUS }

/**
 * The way back from an AirPlay speaker (DACP, Apple's remote control protocol), the same as in the Windows app. A volume
 * button on a HomePod, a Sonos or an AV receiver doesn't change anything by itself: the speaker asks the device it plays
 * from, which then sends the new volume. It finds this phone as "iTunes_Ctrl_" + the DACP-ID of the AirPlay session.
 *
 * Only the speaker of a running session is listened to: a request has to come from its address and carry the random
 * Active-Remote number that session was started with ([find]).
 */
class RemoteControl(
    private val find: (InetAddress, String) -> AirPlayOutput?,
    private val act: (AirPlayOutput, RemoteAction, Int) -> Unit,
    private val volumeOf: (AirPlayOutput) -> Int,
    bind: InetAddress? = null,
) {
    private val server = ServerSocket(0, 8, bind)
    val port: Int get() = server.localPort
    @Volatile private var running = true
    private val connections = AtomicInteger(0)
    private var nsd: NsdManager? = null
    private var listener: NsdManager.RegistrationListener? = null

    init {
        thread(isDaemon = true, name = "airplay-remote") { accept() }
    }

    /** Announces this phone to the speakers (mDNS, through Android: needs no permission). */
    fun announce(ctx: Context, dacpId: String) {
        val info = NsdServiceInfo().apply {
            serviceName = "iTunes_Ctrl_$dacpId"
            serviceType = "_dacp._tcp"
            port = this@RemoteControl.port
            setAttribute("txtvers", "1")
            setAttribute("Ver", "131073")
            setAttribute("DbId", dacpId)
        }
        val l = object : NsdManager.RegistrationListener {
            override fun onServiceRegistered(i: NsdServiceInfo) { Log.i(TAG, "AirPlay remote: announced as ${i.serviceName}") }
            override fun onRegistrationFailed(i: NsdServiceInfo, error: Int) { Log.w(TAG, "AirPlay remote: can't announce ($error)") }
            override fun onServiceUnregistered(i: NsdServiceInfo) {}
            override fun onUnregistrationFailed(i: NsdServiceInfo, error: Int) {}
        }
        runCatching {
            val m = ctx.getSystemService(Context.NSD_SERVICE) as NsdManager
            m.registerService(info, NsdManager.PROTOCOL_DNS_SD, l)
            nsd = m
            listener = l
        }.onFailure { Log.w(TAG, "AirPlay remote: can't announce", it) }
    }

    private fun accept() {
        while (running) {
            val s = try { server.accept() } catch (e: IOException) { if (!running) return else continue }
            // A speaker keeps one connection open; more at once isn't a speaker
            if (connections.incrementAndGet() > 8) {
                connections.decrementAndGet()
                runCatching { s.close() }
                continue
            }
            thread(isDaemon = true, name = "airplay-remote-client") { try { serve(s) } finally { connections.decrementAndGet() } }
        }
    }

    private fun serve(sock: Socket) {
        try {
            sock.use { s ->
                s.soTimeout = 60_000 // speakers keep the connection for the next button press
                val input = s.getInputStream()
                val out = s.getOutputStream()
                while (running) {
                    val lines = (readHead(input) ?: return).split('\n').map { it.trim() }
                    val target = lines[0].split(' ').getOrNull(1)
                    val remote = lines.drop(1).map { it.split(':', limit = 2) }
                        .firstOrNull { it.size == 2 && it[0].trim().equals("Active-Remote", ignoreCase = true) }?.get(1)?.trim()
                    val o = if (target != null && remote != null) find(s.inetAddress, remote) else null
                    out.write(if (o == null || target == null) answer("403 Forbidden") else run(o, target))
                    out.flush()
                    if (target == null || remote == null) return
                }
            }
        } catch (_: IOException) {
        }
    }

    private fun run(o: AirPlayOutput, target: String): ByteArray {
        val c = parse(target)
        if (c == null) {
            // "getproperty?properties=dmcp.volume": a speaker that shows this phone's volume
            return if (target.startsWith("/ctrl-int/1/getproperty") && target.contains("dmcp.volume")) answer("200 OK", volumeProperty(volumeOf(o)))
            else answer("501 Not Implemented")
        }
        Log.i(TAG, "${o.device.name}: its remote: ${c.first}${if (c.first == RemoteAction.SET_VOLUME) " ${c.second}" else ""}")
        act(o, c.first, c.second)
        return answer("204 No Content")
    }

    /** One request up to its empty line (no body is ever needed); null when the connection ends or sends too much. */
    private fun readHead(s: InputStream): String? {
        val b = ByteArrayOutputStream()
        var line = 0 // characters in the current line, its line break left out
        while (b.size() < 4096) {
            val c = s.read()
            if (c < 0) return null
            b.write(c)
            if (c == '\n'.code) {
                if (line == 0) b.toString("ISO-8859-1").trim().let { if (it.isNotEmpty()) return it }
                line = 0
            } else if (c != '\r'.code) line++
        }
        return null
    }

    fun close() {
        running = false
        listener?.let { l -> runCatching { nsd?.unregisterService(l) } }
        listener = null
        runCatching { server.close() }
    }

    companion object {
        private const val TAG = "SoundBeam"

        /** The command in a request such as "/ctrl-int/1/volumeup", with its volume if it sets one. */
        fun parse(target: String): Pair<RemoteAction, Int>? {
            val prefix = "/ctrl-int/1/"
            if (!target.startsWith(prefix)) return null
            val parts = target.removePrefix(prefix).split('?', limit = 2)
            return when (parts[0]) {
                "volumeup" -> RemoteAction.VOLUME_UP to 0
                "volumedown" -> RemoteAction.VOLUME_DOWN to 0
                "mutetoggle" -> RemoteAction.TOGGLE_MUTE to 0
                "playpause" -> RemoteAction.PLAY_PAUSE to 0
                "play", "playresume" -> RemoteAction.PLAY to 0
                "pause" -> RemoteAction.PAUSE to 0
                "stop" -> RemoteAction.STOP to 0
                "nextitem" -> RemoteAction.NEXT to 0
                "previtem" -> RemoteAction.PREVIOUS to 0
                "setproperty" -> parts.getOrNull(1)?.split('&')?.firstNotNullOfOrNull { pair ->
                    val (k, raw) = pair.split('=', limit = 2).takeIf { it.size == 2 } ?: return@firstNotNullOfOrNull null
                    val v = runCatching { java.net.URLDecoder.decode(raw, "UTF-8").toDouble() }.getOrNull()?.takeIf { it.isFinite() }
                        ?: return@firstNotNullOfOrNull null
                    when (k) {
                        "dmcp.volume" -> RemoteAction.SET_VOLUME to v.coerceIn(0.0, 100.0).roundToInt()
                        "dmcp.device-volume" -> RemoteAction.SET_VOLUME to fromDb(v) // AirPlay's scale, in dB
                        else -> null
                    }
                }
                else -> null
            }
        }

        /** AirPlay's volume in dB (-30 to 0; -144 is mute) as 0-100. */
        fun fromDb(db: Double): Int = if (db <= -144) 0 else ((db + 30) / 30 * 100).coerceIn(0.0, 100.0).roundToInt()

        /** DMAP "cmgt": status 200 and the volume. */
        fun volumeProperty(volume: Int): ByteArray {
            fun tag(name: String, v: Int) = name.toByteArray() + byteArrayOf(0, 0, 0, 4, (v shr 24).toByte(), (v shr 16).toByte(), (v shr 8).toByte(), v.toByte())
            val body = tag("mstt", 200) + tag("cmvo", volume)
            return "cmgt".toByteArray() + byteArrayOf(0, 0, 0, body.size.toByte()) + body
        }

        private fun answer(status: String, body: ByteArray? = null): ByteArray =
            ("HTTP/1.1 $status\r\nDAAP-Server: SoundBeam\r\n" + (if (body != null) "Content-Type: application/x-dmap-tagged\r\n" else "") +
                "Content-Length: ${body?.size ?: 0}\r\n\r\n").toByteArray() + (body ?: ByteArray(0))
    }
}
