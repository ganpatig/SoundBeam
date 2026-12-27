package dev.soundbeam

import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.airplay.AirPlayMaster
import dev.soundbeam.airplay.AirPlayOutput
import dev.soundbeam.airplay.RemoteAction
import dev.soundbeam.airplay.RemoteControl
import dev.soundbeam.core.Device
import dev.soundbeam.core.Output
import dev.soundbeam.core.Protocol
import dev.soundbeam.core.StreamEnv
import dev.soundbeam.net.HeosClient
import dev.soundbeam.net.HttpStreamServer
import dev.soundbeam.net.Renderer
import dev.soundbeam.net.SsdpScanner
import dev.soundbeam.net.Upnp
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.net.URL
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

/** Who controls a speaker: its buttons, and only the devices and speakers that should. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class SpeakerControlTest {
    private val loopback = InetAddress.getLoopbackAddress()

    // ------------------------------------------------------------------ letting go

    /** A speaker that takes a moment to say that it has stopped, and notes when it's cut short. */
    private class SlowGoodbye : Output(Device("test:1", "Kitchen", Protocol.DLNA, "127.0.0.1", 0)) {
        val connecting = CountDownLatch(1)
        val mayConnect = CountDownLatch(1)
        val saying = CountDownLatch(1)
        private val inside = AtomicInteger()
        @Volatile var cutShort = false

        override fun start(env: StreamEnv) { connecting.countDown(); mayConnect.await() }
        override fun stop(tell: Boolean) {
            if (inside.incrementAndGet() > 1) cutShort = true
            saying.countDown()
            Thread.sleep(150)
            inside.decrementAndGet()
        }
        override fun applyVolume(percent: Int) {}
    }

    private object NoEnv : StreamEnv {
        override val localIp = "127.0.0.1"
        override val httpPort = 0
        override val streamKey = ""
        override fun artworkUrl(): String? = null
        override val airplay: AirPlayMaster get() = error("none")
        override fun run(block: suspend () -> Unit) {}
    }

    /** 1.0.0 closed the connection meanwhile, and the next one came while the speaker was still stopping. */
    @Test
    fun letGoJustAsItBeginsToPlayASpeakerStillSaysThatItHasStopped() {
        val o = SlowGoodbye()
        val run = thread { o.run(NoEnv) }
        assertTrue(o.connecting.await(5, TimeUnit.SECONDS))
        val gone = thread { o.shutdown(tell = true) }
        assertTrue(o.saying.await(5, TimeUnit.SECONDS)) // one thread says goodbye,
        o.mayConnect.countDown() // and the one that connected it finds that nobody wants it any more
        for (t in listOf(run, gone)) { t.join(5_000); assertFalse(t.isAlive) }
        assertFalse(o.cutShort)
    }

    // ------------------------------------------------------------------ AirPlay speakers' buttons

    @Test
    fun remoteCommandsAreRead() {
        val c = "/ctrl-int/1/"
        assertEquals(RemoteAction.VOLUME_UP to 0, RemoteControl.parse(c + "volumeup"))
        assertEquals(RemoteAction.TOGGLE_MUTE to 0, RemoteControl.parse(c + "mutetoggle"))
        assertEquals(RemoteAction.SET_VOLUME to 42, RemoteControl.parse(c + "setproperty?dmcp.volume=42"))
        assertEquals(RemoteAction.SET_VOLUME to 100, RemoteControl.parse(c + "setproperty?dmcp.volume=400"))
        assertEquals(RemoteAction.SET_VOLUME to 50, RemoteControl.parse(c + "setproperty?dmcp.device-volume=-15.000000"))
        assertEquals(RemoteAction.SET_VOLUME to 0, RemoteControl.parse(c + "setproperty?dmcp.device-volume=-144"))
        for (bad in listOf(c + "setproperty?dmcp.volume=NaN", c + "setproperty", c + "quitapp", "/login")) assertNull(bad, RemoteControl.parse(bad))
    }

    private fun ask(port: Int, target: String, remote: String?): String = Socket(loopback, port).use { s ->
        s.soTimeout = 5000
        s.getOutputStream().write("GET $target HTTP/1.1\r\nHost: phone\r\n${remote?.let { "Active-Remote: $it\r\n" } ?: ""}\r\n".toByteArray())
        val buf = ByteArray(1024)
        val n = s.getInputStream().read(buf)
        String(buf, 0, n).substringBefore("\r\n")
    }

    @Test
    fun onlyTheSpeakerOfASessionIsListenedTo() {
        val o = AirPlayOutput(Device("airplay:AABB", "Kitchen", Protocol.AIRPLAY, "127.0.0.1", 0))
        val did = CopyOnWriteArrayList<Pair<RemoteAction, Int>>()
        val r = RemoteControl({ from, id -> if (id == o.remoteId && from == loopback) o else null }, { _, a, v -> did += a to v }, { 33 }, loopback)
        try {
            assertEquals("HTTP/1.1 204 No Content", ask(r.port, "/ctrl-int/1/volumeup", o.remoteId))
            assertEquals(listOf(RemoteAction.VOLUME_UP to 0), did.toList())
            assertEquals("HTTP/1.1 200 OK", ask(r.port, "/ctrl-int/1/getproperty?properties=dmcp.volume", o.remoteId))
            // Anyone else on the network: no number, or a wrong one
            assertEquals("HTTP/1.1 403 Forbidden", ask(r.port, "/ctrl-int/1/volumeup", null))
            assertEquals("HTTP/1.1 403 Forbidden", ask(r.port, "/ctrl-int/1/setproperty?dmcp.volume=100", "1"))
            assertEquals(1, did.size)
            assertNotEquals(o.remoteId, AirPlayOutput(o.device).remoteId)
        } finally {
            r.close()
        }
    }

    // ------------------------------------------------------------------ the stream

    private fun fetch(port: Int, path: String, want: Int): Pair<Int, Int> {
        val c = URL("http://127.0.0.1:$port$path").openConnection() as HttpURLConnection
        c.connectTimeout = 3000
        c.readTimeout = 1500
        if (c.responseCode != 200) return c.responseCode to 0
        var total = 0
        val buf = ByteArray(65536)
        val end = System.currentTimeMillis() + 5000
        try {
            while (total < want && System.currentTimeMillis() < end) {
                val n = c.inputStream.read(buf)
                if (n < 0) break
                total += n
            }
        } catch (_: java.net.SocketTimeoutException) { // nothing more at once
        }
        c.disconnect()
        return 200 to total
    }

    @Test
    fun onlyWithTheKeyAndWithAFullBufferAtOnce() {
        val s = HttpStreamServer(key = "k".repeat(32), preferredPort = 0, delayForHost = { 0 }, icyTitle = { "x" }, artwork = { null })
        val port = s.start()
        try {
            assertEquals(404, fetch(port, "/stream.wav", 1).first)
            assertEquals(404, fetch(port, "/${"0".repeat(32)}/stream.wav", 1).first)
            repeat(100) { s.writeWav(ByteArray(1024), 1024) } // playing just started
            val head = HttpStreamServer.HEAD_START_MS / 1000 * 44100 * 4
            val (code, bytes) = fetch(port, "/${"k".repeat(32)}/stream.wav", head)
            assertEquals(200, code)
            // A Chromecast fed just as the sound comes plays for a second, then stops to buffer for twenty
            assertTrue("$bytes of $head", bytes >= head * 0.95)
        } finally {
            s.stop()
        }
    }

    /** Someone who sends a request bit by bit can't keep the speakers' places busy. */
    @Test
    fun aRequestThatTricklesInIsCutOff() {
        val s = HttpStreamServer(key = "k".repeat(32), preferredPort = 0, delayForHost = { 0 }, icyTitle = { "x" }, artwork = { null })
        s.requestWithin = 400
        try {
            Socket("127.0.0.1", s.start()).use { c ->
                val began = System.nanoTime()
                val sent = runCatching { while (System.nanoTime() - began < 5_000_000_000) { c.getOutputStream().write('A'.code); Thread.sleep(40) } }
                assertTrue("cut off after ${(System.nanoTime() - began) / 1_000_000} ms", sent.isFailure && System.nanoTime() - began < 3_000_000_000)
            }
        } finally {
            s.stop()
        }
    }

    // ------------------------------------------------------------------ speakers' answers

    /** Something that calls itself a speaker and never stops answering doesn't fill the phone's memory. */
    @Test
    fun anEndlessAnswerIsAnError() {
        fun endless(address: String, port: Int, ask: (Int) -> Unit) = ServerSocket(port, 1, InetAddress.getByName(address)).use { l ->
            thread(isDaemon = true) { runCatching { l.accept().use { c -> val some = ByteArray(8192) { 'x'.code.toByte() }; while (true) c.getOutputStream().write(some) } } }
            val r = runCatching { ask(l.localPort) }
            assertTrue("$r", r.exceptionOrNull() is java.io.IOException)
        }
        endless("127.0.0.1", 0) { p -> dev.soundbeam.airplay.RtspConnection("127.0.0.1", p).run { connect(); try { request("OPTIONS", "*") } finally { close() } } }
        endless("127.0.0.9", HeosClient.PORT) { HeosClient("127.0.0.9").connect().use { it.players() } }
    }

    @Test
    fun onlyTheDeviceThatAnsweredIsAskedAndCommanded() {
        val speaker = InetAddress.getByName("192.168.1.20")
        assertTrue(SsdpScanner.isFrom("http://192.168.1.20:1400/xml/device_description.xml", speaker))
        assertFalse(SsdpScanner.isFrom("http://192.168.1.1/admin", speaker))
        assertFalse(SsdpScanner.isFrom("file:///data/local.prop", speaker))
        val xml = """<root xmlns="urn:schemas-upnp-org:device-1-0"><device><friendlyName>Den</friendlyName><UDN>uuid:1</UDN><serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType><controlURL>/AVTransport/Control</controlURL></service>
            <service><serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType><controlURL>http://192.168.1.1/setup.cgi</controlURL></service>
            </serviceList></device></root>"""
        val r = SsdpScanner.parse(xml, "http://192.168.1.20:1400/d.xml")!!
        assertEquals("http://192.168.1.20:1400/AVTransport/Control", r.avTransportUrl)
        assertNull(r.renderingControlUrl) // it pointed at the router
        assertNull(SsdpScanner.parse("<!DOCTYPE root [<!ENTITY a \"b\">]>$xml", "http://192.168.1.20:1400/d.xml"))
    }

    /** Letting go of a UPnP speaker (Sonos, DLNA) that another app has taken over meanwhile. */
    @Test
    fun onlyOurOwnMusicIsStopped() {
        for ((plays, stops) in listOf(
            "http://10.0.0.2:5000/abc123/stream.wav" to true, "x-rincon-mp3radio://10.0.0.2:5000/abc123/stream.aac" to true,
            "" to true, // it can't say
            "x-sonos-spotify:spotify%3atrack%3a1" to false,
        )) {
            val asked = CopyOnWriteArrayList<String>()
            ServerSocket(0, 8, InetAddress.getByName("127.0.0.1")).use { l ->
                thread(isDaemon = true) {
                    while (true) (try { l.accept() } catch (_: Exception) { return@thread }).use { c ->
                        val got = StringBuilder()
                        val buf = ByteArray(8192)
                        while (!got.contains("</s:Envelope>")) got.append(String(buf, 0, c.getInputStream().read(buf)))
                        val action = Regex("#(\\w+)\"").find(got)!!.groupValues[1]
                        asked += action
                        val body = "<s:Envelope><s:Body><u:${action}Response><CurrentURI>$plays</CurrentURI></u:${action}Response></s:Body></s:Envelope>"
                        c.getOutputStream().write("HTTP/1.1 200 OK\r\nContent-Length: ${body.length}\r\nConnection: close\r\n\r\n$body".toByteArray())
                    }
                }
                Upnp.stopOurs(Renderer("u", "Kitchen", "127.0.0.1", "", "", "http://127.0.0.1:${l.localPort}/av", "urn:schemas-upnp-org:service:AVTransport:1", null, null), "abc123")
            }
            assertEquals(plays, if (stops) listOf("GetMediaInfo", "Stop") else listOf("GetMediaInfo"), asked.toList())
        }
    }

    @Test
    fun repliesAreReadWhateverTheirPrefix() {
        assertEquals("42", Upnp.value("<s:Envelope><CurrentVolume>42</CurrentVolume></s:Envelope>", "CurrentVolume"))
        assertEquals("42", Upnp.value("<u:CurrentVolume dt:dt=\"ui2\"> 42 </u:CurrentVolume>", "CurrentVolume"))
        assertNull(Upnp.value("<CurrentVolumeDB>42</CurrentVolumeDB>", "CurrentVolume"))
        val meta = Upnp.value("<TrackMetaData>&lt;DIDL-Lite&gt;&lt;dc:title&gt;Rock &amp;amp; Roll&lt;/dc:title&gt;&lt;/DIDL-Lite&gt;</TrackMetaData>", "TrackMetaData")!!
        assertEquals("Rock & Roll", Upnp.value(meta, "title"))
        val heos = JSONObject("""{"heos":{"command":"player/get_volume","result":"success","message":"pid=-12&level=33"}}""")
        assertEquals("33", HeosClient.arg(heos, "level"))
        assertNull(HeosClient.arg(heos, "state"))
    }
}
