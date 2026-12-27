package dev.soundbeam.handoff

import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.RealTime
import dev.soundbeam.until
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import org.json.JSONObject
import org.junit.Assert.assertNull
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.concurrent.thread
import kotlin.experimental.xor
import kotlin.random.Random

/** The link over real sockets, and what strangers can do to it: nothing. The same as NetTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class NetTest {
    @get:Rule val time = RealTime()
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)

    private inner class Device(id: String, address: String, code: String = CODE, knows: Map<String, KnownPeer> = emptyMap(), everyone: List<String> = emptyList()) {
        val got = CopyOnWriteArrayList<JSONObject>()
        val known = KnownPeers({ null }, {}).also { k -> knows.forEach { (i, p) -> k.change(i, p) } }
        val net = Net(null, id, code, known, scope, bind = InetAddress.getByName(address), everyone = { everyone.map(InetAddress::getByName) })
            .also { it.received = { m, _ -> got += m } }
    }
    private fun hello(name: String = "a") = JSONObject().put("type", "hello").put("name", name)

    @Test fun straightFromOneToTheOther() {
        // Devices that met before know each other's address
        val a = Device("a", "127.0.4.1", knows = mapOf("b" to KnownPeer("b", "windows", "127.0.4.2:47810")))
        val b = Device("b", "127.0.4.2")
        val other = Device("c", "127.0.4.3", "AAAA-BBBB-CCCC")
        a.net.send(hello(), "b")
        until("b hears it") { b.got.size == 1 }
        assertEquals("hello" to "a", b.got[0].getString("type") to b.got[0].getString("from"))
        b.net.send(hello("b"), "a") // it knows the way back now
        until("a hears the answer") { a.got.size == 1 }
        assertTrue(other.got.isEmpty())
        listOf(a, b, other).forEach { it.net.close() }
    }

    @Test fun devicesThatNeverMetFindEachOther() {
        val a = Device("a", "127.0.4.21", everyone = listOf("127.0.4.22", "127.0.4.23"))
        val b = Device("b", "127.0.4.22")
        val stranger = Device("c", "127.0.4.23", "AAAA-BBBB-CCCC")
        a.net.tell(hello())
        until("b hears it") { b.got.size == 1 }
        b.net.send(hello("b"), "a")
        until("a hears the answer") { a.got.size == 1 }
        assertTrue("another code hears nothing", stranger.got.isEmpty())
        listOf(a, b, stranger).forEach { it.net.close() }
    }

    @Test fun strangersAndRecordingsAreIgnored() {
        val b = Device("b", "127.0.4.12")
        val keys = Proto.Keys(CODE)
        val u = DatagramSocket(0, InetAddress.getByName("127.0.4.11"))
        fun send(p: ByteArray) = u.send(DatagramPacket(p, p.size, InetAddress.getByName("127.0.4.12"), Proto.PORT))
        fun packet(seq: Int, old: Long = 0, k: Proto.Keys = keys, to: String = "b") =
            Proto.seal(k, JSONObject().put("type", "want").put("from", "a").put("to", to).put("seq", seq).put("ts", System.currentTimeMillis() - old).toString())
        val good = packet(1)
        send(good)
        until("the first counts") { b.got.size == 1 }
        send(good)                                              // recorded and sent again
        val elsewhere = DatagramSocket(0, InetAddress.getByName("127.0.4.13"))
        elsewhere.send(DatagramPacket(good, good.size, InetAddress.getByName("127.0.4.12"), Proto.PORT)) // ... from another place
        Thread.sleep(100)
        b.net.send(hello(), "a")
        val answer = DatagramPacket(ByteArray(2000), 2000)
        u.soTimeout = 2_000
        u.receive(answer) // the answer still goes to the device itself
        assertEquals("a", JSONObject(Proto.open(keys, answer.data, answer.length)!!).getString("to"))
        elsewhere.close()
        send(packet(3, old = -180_000))                         // one from the future
        send(packet(2, old = 180_000))                          // an old one
        Thread.sleep(100)
        assertNull("an old message or two don't mean that a clock is wrong", b.net.clockOff)
        send(packet(4, k = Proto.Keys("AAAA-BBBB-CCCC")))       // another code
        send(packet(5, to = "c"))                               // for someone else
        send(packet(6).also { it[40] = it[40] xor 1 })          // changed on the way
        val r = Random(1)
        for (i in 0 until 500) send(r.nextBytes(r.nextInt(1400)).also { x -> if (i % 2 == 0 && x.size > 3) "SB3".toByteArray().copyInto(x) }) // rubbish of every size
        for (json in listOf("[]", "null", "{}", "{\"from\":5}", "{\"from\":\"a\",\"ts\":\"x\"}", "{\"from\":{}}", "not json", "")) send(Proto.seal(keys, json))
        val last = packet(7)
        until("the last counts") { send(last); b.got.size == 2 } // and it still listens (a busy one loses a few of so many at once; the same one again never counts twice)
        Thread.sleep(200)
        assertEquals(2, b.got.size)
        b.net.close()
        u.close()
    }

    /** What waited while this phone slept is old, and nothing else. A wrong clock is wrong by the same for as long as it's wrong. */
    @Test fun anOldMessageIsNoWrongClock() {
        val c = Clocks()
        assertTrue(c.counts("a", 80, 0.0))
        assertTrue("a little wrong doesn't matter", c.counts("a", -115_000, 1.0))
        // Three messages that waited through a night, all heard on waking up; then the usual ones
        for (waited in listOf(1_560_000L, 1_500_000L, 1_498_500L)) assertFalse(c.counts("a", waited, 10.0))
        assertNull(c.off)
        assertTrue(c.counts("a", 40, 12.0))
        // Recorded, and sent again and again
        for (i in 0..20) assertFalse(c.counts("a", 200_000L + i * 4_000, 20.0 + i * 4))
        assertNull(c.off)
        // A tablet that thinks it's an hour ago
        assertFalse(c.counts("tablet", 3_600_100, 100.0))
        assertNull(c.off)
        assertFalse(c.counts("tablet", 3_600_180, 102.0))
        assertNull(c.off)
        assertFalse(c.counts("tablet", 3_600_090, 106.0))
        assertEquals(60L, c.off!! / 60_000)
        assertTrue("the others are fine", c.counts("a", 40, 107.0))
        assertEquals(60L, c.off!! / 60_000)
        assertTrue("its clock is set right", c.counts("tablet", 40, 110.0))
        assertNull(c.off)
    }

    /** Another pair code is another family: the old one's last message is dealt with before the change, never after it. */
    @Test fun nothingFromTheOldFamilyComesAfterANewCode() {
        val b = Device("b", "127.0.4.32")
        val u = DatagramSocket(0, InetAddress.getByName("127.0.4.31"))
        fun say(k: Proto.Keys, seq: Int) = Proto.seal(k, JSONObject().put("type", "hello").put("from", "a").put("seq", seq).put("ts", System.currentTimeMillis()).toString())
            .let { u.send(DatagramPacket(it, it.size, InetAddress.getByName("127.0.4.32"), Proto.PORT)) }
        val busy = CountDownLatch(1)
        val go = CountDownLatch(1)
        b.net.received = { m, _ -> b.got += m; busy.countDown(); go.await(10, TimeUnit.SECONDS) }
        val old = Proto.Keys(CODE)
        say(old, 1)
        assertTrue(busy.await(5, TimeUnit.SECONDS))
        val at = System.nanoTime()
        val new = Proto.Keys("AAAA-BBBB-CCCC")
        val enough = (System.nanoTime() - at) / 1_000_000 * 2 + 400
        val change = thread { b.net.codeChanged("AAAA-BBBB-CCCC") }
        change.join(enough)
        assertTrue("it waits for the message that's being dealt with", change.isAlive)
        go.countDown()
        change.join(5_000)
        assertFalse(change.isAlive)
        say(old, 2)
        say(new, 3)
        until("the new family is heard") { b.got.any { it.getInt("seq") == 3 } }
        assertEquals("and the old one isn't", listOf(1, 3), b.got.map { it.getInt("seq") })
        b.net.close()
        say(new, 4)
        Thread.sleep(100)
        assertEquals("nothing after it's closed", 2, b.got.size)
        u.close()
    }

    /** An older or newer SoundBeam with the same code may say things in another form. */
    @Test fun strangeMessagesFromYourOwnDevicesBreakNothing() {
        val air = Air()
        val phone = PretendDevice(air, "Phone", PretendBuds())
        val odd = air.join("odd")
        for (json in listOf(
            """{"type":"hello"}""", """{"type":"hello","name":5,"hs":"x","sp":7}""", """{"type":"hello","name":null,"hs":[1,{"h":5},{"h":"zz"}],"sp":[{},{"i":5},{"i":[1,2]}]}""",
            """{"type":"want"}""", """{"type":"want","h":5,"id":[]}""", """{"type":"ok"}""", """{"type":"spvol","i":["x"],"v":"loud"}""", """{"type":"spwant"}""", """{"type":7}""", """{"type":"new thing"}""", "{}",
        )) odd.tell(JSONObject(json))
        Thread.sleep(300)
        odd.tell(JSONObject("""{"type":"hello","name":"Desk","plat":"windows"}"""))
        until("it still listens") { phone.knows("Desk") }
        phone.close()
        air.close()
    }
}
