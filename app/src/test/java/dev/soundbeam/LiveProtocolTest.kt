package dev.soundbeam

import dev.soundbeam.live.LiveBuffer
import dev.soundbeam.live.LiveProtocol
import dev.soundbeam.live.LiveSender
import dev.soundbeam.live.LiveTiming
import dev.soundbeam.ui.closer
import dev.soundbeam.ui.inStep
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress

class LiveProtocolTest {

    @Test
    fun packetRoundTrip() {
        val pcm = ShortArray(512) { (it * 37 - 9000).toShort() }
        val bytes = LiveProtocol.encode(LiveProtocol.TYPE_AUDIO, 42, 44100, 2, pcm, 0, 256)
        assertEquals(LiveProtocol.HEADER + 1024, bytes.size)
        val p = LiveProtocol.decode(bytes, bytes.size)!!
        assertEquals(LiveProtocol.TYPE_AUDIO, p.type)
        assertEquals(42L, p.seq)
        assertEquals(44100, p.sampleRate)
        assertArrayEquals(pcm, p.pcm)

        val info = LiveProtocol.encode(LiveProtocol.TYPE_INFO, 0, 44100, 2, null, 0, 0, text = "Ganpati's S23")
        assertEquals("Ganpati's S23", LiveProtocol.decode(info, info.size)!!.text)
        val due = LiveProtocol.encode(LiveProtocol.TYPE_DUE, 0, 44100, 2, null, 0, 0, text = "185")
        assertEquals("185", LiveProtocol.decode(due, due.size)!!.text)
        assertNull(LiveProtocol.decode(ByteArray(20), 20))
    }

    /** While a phone listens, anyone on the same Wi-Fi can send it something. */
    @Test
    fun nonsenseIsIgnored() {
        val pcm = ShortArray(512)
        for (rate in listOf(0, -1, 7_999, 192_001, Int.MAX_VALUE, Int.MIN_VALUE))
            LiveProtocol.encode(LiveProtocol.TYPE_AUDIO, 1, rate, 2, pcm, 0, 256).let { assertNull("$rate", LiveProtocol.decode(it, it.size)) }
        LiveProtocol.encode(LiveProtocol.TYPE_AUDIO, 1, 44100, 2, pcm, 0, 0).let { assertNull("nothing in it", LiveProtocol.decode(it, it.size)) }
        val r = kotlin.random.Random(1)
        repeat(20_000) {
            val b = r.nextBytes(r.nextInt(5, 1500))
            "SBL1".toByteArray().copyInto(b)
            b[4] = r.nextInt(6).toByte()
            val p = LiveProtocol.decode(b, b.size) ?: return@repeat
            if (p.type != LiveProtocol.TYPE_AUDIO) return@repeat
            assertTrue(p.sampleRate in 8_000..192_000 && p.pcm.isNotEmpty() && p.channels in 1..2)
            LiveBuffer(p.sampleRate, p.channels).run { push(p.seq, p.pcm); push(p.seq + r.nextInt(20), p.pcm); read(ShortArray(480), 240) }
        }
    }

    /** What the one who listens reads about it. */
    @Test
    fun howItFitsThePicture() {
        assertEquals("In step with the picture", inStep(LiveTiming(71, 48, 0)))
        assertEquals("In step with the picture (120 ms, too little to notice)", inStep(LiveTiming(140, 123, 90)))
        assertEquals("About 240 ms behind the picture, 190 of them from the Bluetooth headphones", inStep(LiveTiming(262, 241, 188)))
        assertEquals("About 160 ms behind the picture, because of the Bluetooth headphones", inStep(LiveTiming(230, 158, 188)))
        assertEquals("About 180 ms behind the picture", inStep(LiveTiming(74, 178, 0)))
        // The other device has an older SoundBeam, which doesn't say when its picture shows
        assertEquals("Delay about 260 ms, 190 of them from the Bluetooth headphones", inStep(LiveTiming(262, null, 188)))
        assertEquals("Delay about 70 ms", inStep(LiveTiming(71, null, 0)))
        // And what helps, if it's late
        assertNull(closer(LiveTiming(140, 123, 90)))
        assertTrue("Wired ones" in closer(LiveTiming(262, 241, 188))!!)
        assertTrue("the picture waits for those" in closer(LiveTiming(74, 178, 0))!!)
    }

    /** Real UDP over loopback: sender -> socket -> decoder -> reserve. */
    @Test
    fun loopbackStreamDeliversAudio() {
        DatagramSocket(0, InetAddress.getLoopbackAddress()).use { rx ->
            rx.soTimeout = 1000
            val sender = LiveSender("127.0.0.1", rx.localPort, "test", 44100, 2)
            var ms = 0L
            val b = LiveBuffer(44100, 2) { ms }
            b.playAt(44100)
            val block = ShortArray(512) { if (it % 2 == 0) 3000 else -5000 } // what the capture thread hands over
            val buf = ByteArray(4096)
            val out = ShortArray(512)
            var heardAfter = -1
            repeat(20) { k ->
                sender.send(block, block.size)
                val p = DatagramPacket(buf, buf.size)
                rx.receive(p)
                val pkt = LiveProtocol.decode(buf, p.length)!!
                b.push(pkt.seq, pkt.pcm)
                b.read(out, 256)
                ms += 6
                if (heardAfter < 0 && out[256].toInt() == 3000) heardAfter = k + 1
            }
            sender.sendDue(190)
            val p = DatagramPacket(buf, buf.size)
            rx.receive(p)
            assertEquals("190", LiveProtocol.decode(buf, p.length)!!.text)
            sender.close()
            assertEquals(3000, out[0].toInt())
            assertEquals(-5000, out[1].toInt())
            assertTrue("$heardAfter packets", heardAfter in 5..7)
        }
    }
}
