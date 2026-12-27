package dev.soundbeam

import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.net.CastClient
import dev.soundbeam.net.CastException
import dev.soundbeam.net.LocalAddress
import dev.soundbeam.net.pickLocalAddress
import org.json.JSONArray
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config
import org.robolectric.annotation.ConscryptMode
import java.io.DataInputStream
import java.io.OutputStream
import java.net.InetAddress
import java.security.KeyStore
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.LinkedBlockingQueue
import java.util.concurrent.TimeUnit
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLServerSocket
import kotlin.concurrent.thread

/**
 * The Cast sender against a pretend Chromecast on this computer: a TLS server with a self-signed certificate, as
 * real ones have, speaking the Cast v2 framing. Its media player answers LOAD the way each test says.
 */
@RunWith(AndroidJUnit4::class) // for Android's own org.json
@Config(sdk = [34])
@ConscryptMode(ConscryptMode.Mode.OFF) // the JDK's TLS on both ends: Robolectric's Conscrypt can't be a TLS server here
class CastClientTest {

    private class FakeCast(val onLoad: (FakeCast, JSONObject) -> Unit) : AutoCloseable {
        private val server: SSLServerSocket
        @Volatile private var out: OutputStream? = null
        @Volatile private var running = false

        /** "namespace type destination" of everything the sender sent, in order. */
        val got = CopyOnWriteArrayList<String>()
        val port get() = server.localPort

        init {
            val pass = "pretend".toCharArray()
            val ks = KeyStore.getInstance("PKCS12")
            javaClass.classLoader!!.getResourceAsStream("pretend-chromecast.p12")!!.use { ks.load(it, pass) }
            val kmf = KeyManagerFactory.getInstance("SunX509", "SunJSSE").apply { init(ks, pass) }
            val ctx = SSLContext.getInstance("TLS", "SunJSSE").apply { init(kmf.keyManagers, null, null) }
            server = ctx.serverSocketFactory.createServerSocket(0, 1, InetAddress.getLoopbackAddress()) as SSLServerSocket
            thread(isDaemon = true, name = "pretend-chromecast") { serve() }
        }

        private fun serve() {
            try {
                server.accept().use { s ->
                    out = s.getOutputStream()
                    val din = DataInputStream(s.getInputStream())
                    while (true) {
                        val buf = ByteArray(din.readInt())
                        din.readFully(buf)
                        val f = CastClient.parseFields(buf)
                        val m = JSONObject(f[6]!!)
                        val type = m.getString("type")
                        got += "${f[4]!!.substringAfterLast('.')} $type ${f[3]}"
                        answer(f[4]!!, f[3]!!, type, m)
                    }
                }
            } catch (e: Exception) {
                System.err.println("pretend chromecast: $e") // the sender hung up, normally
            }
        }

        private fun answer(ns: String, to: String, type: String, m: JSONObject) {
            val id = m.optInt("requestId")
            when {
                type == "PING" -> send(HEARTBEAT, "receiver-0", JSONObject().put("type", "PONG"))
                type == "GET_STATUS" && ns == RECEIVER -> status(id)
                type == "LAUNCH" -> { running = true; status(id) }
                type == "STOP" -> { running = false; status(id) }
                type == "LOAD" && to == "t1" -> onLoad(this, m)
            }
        }

        fun status(requestId: Int = 0) {
            val apps = JSONArray()
            if (running) apps.put(JSONObject().put("appId", "CC1AD845").put("sessionId", "s1").put("transportId", "t1"))
            send(
                RECEIVER, "receiver-0",
                JSONObject().put("type", "RECEIVER_STATUS").put("requestId", requestId)
                    .put("status", JSONObject().put("applications", apps).put("volume", JSONObject().put("level", 0.79))),
            )
        }

        fun send(ns: String, from: String, msg: JSONObject) {
            val f = CastClient.frame(from, "sender-0", ns, msg.toString())
            synchronized(this) { out!!.write(f); out!!.flush() }
        }

        override fun close() { runCatching { server.close() } }
    }

    private val open = ArrayList<AutoCloseable>()

    @After
    fun tearDown() = open.forEach { runCatching { it.close() } }

    private fun fake(onLoad: (FakeCast, JSONObject) -> Unit) = FakeCast(onLoad).also { open += it }

    private fun connect(f: FakeCast) = CastClient("127.0.0.1", f.port).also { it.connect(); open += AutoCloseable { it.close() } }

    @Test
    fun startsThePlayerAndReturnsOnceItPlays() {
        val f = fake(::plays)
        val c = connect(f)
        assertEquals(0.79, c.getStatus(5000)!!.getJSONObject("volume").getDouble("level"), 0.001)
        assertEquals(79, c.volume)
        c.load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", "Artist", null)
        assertTrue(f.got.containsAll(listOf("connection CONNECT receiver-0", "receiver LAUNCH receiver-0", "connection CONNECT t1", "media LOAD t1")))
        c.stop()
        Thread.sleep(200)
        assertTrue("receiver STOP receiver-0" in f.got)
    }

    @Test
    fun aFormatTheSpeakerCantPlayIsReportedSoAnotherCanBeTried() {
        val f = fake { f, load ->
            if (load.getJSONObject("media").getString("contentType") == "audio/aac") {
                f.send(MEDIA, "t1", mediaStatus(0, "IDLE", "ERROR"))
                f.send(MEDIA, "t1", JSONObject().put("type", "LOAD_FAILED").put("requestId", load.getInt("requestId")).put("detailedErrorCode", 104))
            } else {
                plays(f, load)
            }
        }
        val c = connect(f)
        try {
            c.load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null)
            fail("AAC should be refused")
        } catch (e: CastException) {
            assertTrue(e.format)
            assertTrue(e.message!!, e.message!!.contains("can't play this kind of audio") && e.message!!.contains("104"))
        }
        c.load("http://10.0.0.5:8765/stream.wav", "audio/wav", "Song", null, null) // the WAV stream then plays
    }

    @Test
    fun aStreamTheSpeakerCantFetchIsReportedWithTheReason() {
        // What happened with the VPN's address: the speaker tries, gives up after a while, and says so
        val f = fake { f, load ->
            f.send(MEDIA, "t1", mediaStatus(load.getInt("requestId"), "BUFFERING", url = load.getJSONObject("media").getString("contentId")))
            f.send(MEDIA, "t1", mediaStatus(0, "IDLE", "ERROR"))
        }
        val c = connect(f)
        try {
            c.load("http://10.99.0.2:8765/stream.aac", "audio/aac", "Song", null, null)
            fail("the load should fail")
        } catch (e: CastException) {
            assertEquals("the speaker couldn't play the audio", e.message)
        }
    }

    @Test
    fun anEndedEarlierSessionOfTheSameStreamIsNotTakenForTheNewOne() {
        // A reconnect loads the same address again, and the speaker reports its earlier session ending as the new one starts
        val f = fake { f, load ->
            f.send(MEDIA, "t1", mediaStatus(0, "IDLE", "INTERRUPTED", load.getJSONObject("media").getString("contentId"), session = 6))
            plays(f, load)
        }
        val c = connect(f)
        val ended = LinkedBlockingQueue<Pair<String, Boolean>>()
        c.onClosed = { why, byTheSpeaker -> ended += why to byTheSpeaker }
        c.load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null)
        assertNull(ended.poll(300, TimeUnit.MILLISECONDS))
    }

    @Test
    fun anotherAppTakingOverEndsPlaybackWithoutStoppingIt() {
        val f = fake(::plays)
        val c = connect(f)
        val ended = LinkedBlockingQueue<Pair<String, Boolean>>()
        c.onClosed = { why, byTheSpeaker -> ended += why to byTheSpeaker }
        c.load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null)
        f.send(MEDIA, "t1", mediaStatus(0, "IDLE", "INTERRUPTED"))
        assertEquals("another app took over the speaker" to true, ended.poll(5, TimeUnit.SECONDS))
        c.stop() // must not stop the other app's player
        Thread.sleep(200)
        assertFalse("receiver STOP receiver-0" in f.got)
    }

    @Test
    fun aStreamThatStopsArrivingIsADropOut() {
        val f = fake(::plays)
        val c = connect(f)
        val ended = LinkedBlockingQueue<Pair<String, Boolean>>()
        c.onClosed = { why, byTheSpeaker -> ended += why to byTheSpeaker }
        c.load("http://10.0.0.5:8765/stream.aac", "audio/aac", "Song", null, null)
        f.send(MEDIA, "t1", mediaStatus(0, "IDLE", "FINISHED"))
        // A drop-out: reconnected, not given up
        assertEquals("the audio stopped reaching the speaker" to false, ended.poll(5, TimeUnit.SECONDS))
    }

    @Test
    fun aVolumeChangedElsewhereIsHeardOf() {
        val f = fake(::plays)
        val c = connect(f)
        val heard = LinkedBlockingQueue<Int>()
        c.onVolume = { heard += it }
        c.getStatus(5000)
        assertEquals(79, heard.poll(5, TimeUnit.SECONDS))
        // "Hey Google, volume 30" on the speaker: it tells everyone connected, then a mute and its end
        for ((level, muted, want) in listOf(Triple(0.3, false, 30), Triple(0.3, true, 0), Triple(0.3, false, 30))) {
            f.send(
                RECEIVER, "receiver-0",
                JSONObject().put("type", "RECEIVER_STATUS").put("requestId", 0)
                    .put("status", JSONObject().put("volume", JSONObject().put("level", level).put("muted", muted))),
            )
            assertEquals(want, heard.poll(5, TimeUnit.SECONDS))
        }
    }

    @Test
    fun errorsAreExplained() {
        assertEquals(true, CastClient.explain(JSONObject("""{"type":"LOAD_FAILED","detailedErrorCode":104}""")).second)
        assertTrue(CastClient.explain(JSONObject("""{"type":"LOAD_FAILED","detailedErrorCode":301}""")).first.contains("couldn't fetch the audio"))
        assertTrue(CastClient.explain(JSONObject("""{"type":"LOAD_CANCELLED"}""")).first.startsWith("another app took over"))
    }

    // ------------------------------------------------------------------ the phone's address

    @Test
    fun aVpnAddressIsNeverGivenToSpeakers() {
        // What the phone did: Android listed the VPN (10.99.0.2) as a Wi-Fi network, ahead of the Wi-Fi itself
        val found = listOf(
            LocalAddress("10.99.0.2", 32, lan = true, vpn = true),
            LocalAddress("10.0.0.5", 24, lan = true, vpn = false),
        )
        assertEquals("10.0.0.5", pickLocalAddress(found, near = "10.0.0.9"))
        assertEquals("10.0.0.5", pickLocalAddress(found, near = null))
    }

    @Test
    fun theAddressOnTheSpeakersOwnNetworkWins() {
        // Wi-Fi and the phone's own hotspot at once, a speaker on each; mobile data's /8 contains the hotspot too
        val found = listOf(
            LocalAddress("10.55.0.9", 8, lan = false, vpn = false),
            LocalAddress("192.168.1.20", 24, lan = true, vpn = false),
            LocalAddress("10.40.18.1", 24, lan = true, vpn = false),
        )
        assertEquals("192.168.1.20", pickLocalAddress(found, "192.168.1.50"))
        assertEquals("10.40.18.1", pickLocalAddress(found, "10.40.18.77"))
        assertEquals("192.168.1.20", pickLocalAddress(found, null))
    }

    @Test
    fun onlyAVpnLeavesTheChoiceToTheCaller() {
        assertNull(pickLocalAddress(listOf(LocalAddress("10.99.0.2", 32, lan = true, vpn = true)), "10.0.0.9"))
    }

    companion object {
        private const val MEDIA = "urn:x-cast:com.google.cast.media"
        private const val RECEIVER = "urn:x-cast:com.google.cast.receiver"
        private const val HEARTBEAT = "urn:x-cast:com.google.cast.tp.heartbeat"

        fun mediaStatus(requestId: Int, state: String, idleReason: String? = null, url: String? = null, session: Int = 7): JSONObject {
            val s = JSONObject().put("mediaSessionId", session).put("playerState", state)
            idleReason?.let { s.put("idleReason", it) }
            url?.let { s.put("media", JSONObject().put("contentId", it)) }
            return JSONObject().put("type", "MEDIA_STATUS").put("requestId", requestId).put("status", JSONArray().put(s))
        }

        private fun plays(f: FakeCast, load: JSONObject) {
            f.send(MEDIA, "t1", mediaStatus(load.getInt("requestId"), "BUFFERING", url = load.getJSONObject("media").getString("contentId")))
            f.send(MEDIA, "t1", mediaStatus(0, "PLAYING"))
        }
    }
}
