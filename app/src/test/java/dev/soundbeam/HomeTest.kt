package dev.soundbeam

import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.core.Device
import dev.soundbeam.core.KnownWay
import dev.soundbeam.core.Protocol
import dev.soundbeam.core.SpeakerMemory
import dev.soundbeam.core.SpeakerState
import dev.soundbeam.core.SpeakerView
import dev.soundbeam.handoff.Air
import dev.soundbeam.handoff.Headset
import dev.soundbeam.handoff.Hub
import dev.soundbeam.handoff.Peer
import dev.soundbeam.handoff.PretendBuds
import dev.soundbeam.handoff.PretendDevice
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** The speakers this phone remembers: there at once, never gone because one search missed them. The same as on Windows. */
class SpeakerMemoryTest {
    private fun airPlay(host: String = "192.168.1.20", port: Int = 7000, txt: Map<String, String> = emptyMap(), kind: Protocol = Protocol.AIRPLAY2) =
        Device("airplay:LR", "Living Room", kind, host, port, txt, model = "Sonos Move 2")
    private fun cast(host: String = "192.168.1.21") = Device("cast:K", "Kitchen", Protocol.CAST, host, 8009)

    @Test fun oneMissedSearchChangesNothing() {
        val m = SpeakerMemory()
        assertTrue(m.found(listOf(airPlay(), cast())))
        assertEquals(listOf("Kitchen", "Living Room"), m.here.map { it.name })
        assertFalse("no news", m.found(listOf(cast())))
        assertFalse(m.searched(setOf("cast:K")) { false })
        assertEquals(2, m.here.size)
        assertTrue("the second time in a row it's gone", m.searched(setOf("cast:K")) { false })
        assertEquals("Kitchen", m.here.single().name)
        assertTrue(m.found(listOf(airPlay())))
        assertEquals(2, m.here.size)
    }

    @Test fun aSpeakerThatPlaysIsNeverTakenOffTheList() {
        val m = SpeakerMemory()
        m.found(listOf(airPlay()))
        val id = m.here[0].key
        repeat(5) { m.searched(emptySet()) { it == id } }
        assertEquals(1, m.here.size)
    }

    @Test fun tomorrowItsBackBeforeAnySearch() {
        val m = SpeakerMemory()
        m.found(listOf(airPlay(), cast()))
        val id = m.here.first { it.name == "Kitchen" }.key
        val next = SpeakerMemory(m.toSave().map { KnownWay(it.device, it.speaker, it.seen) })
        assertTrue("not shown until they answer", next.here.isEmpty())
        assertEquals(listOf("airplay:LR", "cast:K"), next.unconfirmed(false, emptySet()).map { it.id }.sorted())
        assertTrue(next.found(listOf(cast()))) // it answered at the address it had
        assertEquals(id, next.here.single().key)
    }

    @Test fun aNewAddressIsStillTheSameSpeaker() {
        val m = SpeakerMemory()
        m.found(listOf(airPlay()))
        val id = m.here[0].key
        assertTrue(m.found(listOf(airPlay(host = "192.168.1.77"))))
        assertEquals(id to "192.168.1.77", m.here.single().let { it.key to it.options[0].host })
        m.found(listOf(cast("192.168.1.20"))) // someone else gets the old address
        assertEquals(2, m.here.size)
        assertNotEquals(m.here[0].key, m.here[1].key)
    }

    private fun too(host: String) = Device("cast:LR", "Living Room", Protocol.CAST, host, 8009)
    private fun oneEach(m: SpeakerMemory) = m.here.map { it.key }.distinct().size == m.here.size

    /**
     * The router gave a speaker another address. Its two ways are heard there one after the other, and it's one speaker all along:
     * twice on the list, for a moment, would end the app.
     */
    @Test fun aSpeakerThatMovesTakesItsOtherWaysAlong() {
        val m = SpeakerMemory()
        m.found(listOf(airPlay(), too("192.168.1.20")))
        val id = m.here.single().key
        m.searched(setOf("airplay:LR", "cast:LR")) { false }
        m.found(listOf(airPlay(host = "192.168.1.77")))
        assertEquals(id to "192.168.1.77", m.here.single().let { it.key to it.options[0].host })
        assertFalse("something still answers at the old address: that's someone else", m.found(listOf(too("192.168.1.20")), asked = true))
        m.found(listOf(too("192.168.1.77")))
        assertEquals(id to 2, m.here.single().let { it.key to it.options.size })
    }

    /** One got the address of the other while that one was off. They were taken for one speaker then; now both are here. */
    @Test fun twoThatHadTheSameAddressArePutApart() {
        for (order in listOf(listOf(airPlay(), cast()), listOf(cast(), airPlay()))) {
            val m = SpeakerMemory()
            m.found(listOf(airPlay()))
            m.searched(setOf("airplay:LR")) { false }
            m.found(listOf(cast("192.168.1.20")))
            assertEquals(1, m.here.size)
            m.searched(setOf("cast:K")) { false }
            repeat(3) {
                for (d in order) { m.found(listOf(d)); assertTrue(oneEach(m)) }
                assertEquals(listOf("Kitchen", "Living Room"), m.here.map { it.name })
                m.searched(setOf("airplay:LR", "cast:K")) { false }
            }
            val next = SpeakerMemory(m.toSave().map { KnownWay(it.device, it.speaker, it.seen) })
            next.found(listOf(airPlay()), asked = true)
            next.found(listOf(cast()), asked = true)
            assertEquals(2 to true, next.here.size to oneEach(next))
        }
    }

    /** Whatever moves where, and whoever answers for it: no two speakers on the list are the same. */
    @Test fun noTwoAreEverTheSame() {
        val r = kotlin.random.Random(7)
        repeat(300) {
            var m = SpeakerMemory()
            val at = MutableList(4) { it }
            repeat(12) {
                if (r.nextInt(3) == 0) at.shuffle(r)
                if (r.nextInt(4) == 0) at[r.nextInt(4)] = r.nextInt(6)
                val found = HashSet<String>()
                repeat(10) {
                    val box = r.nextInt(4)
                    val cast = r.nextBoolean()
                    val d = Device("$cast:$box", "Box $box", if (cast) Protocol.CAST else Protocol.AIRPLAY2, "10.0.0.${if (r.nextInt(5) == 0) r.nextInt(6) else at[box]}", if (cast) 8009 else 7000)
                    m.found(listOf(d), asked = r.nextInt(4) == 0)
                    found += d.id
                    assertTrue(oneEach(m))
                }
                m.searched(found) { false }
                assertTrue(oneEach(m))
                if (r.nextInt(6) == 0) m = SpeakerMemory(m.toSave().map { KnownWay(it.device, it.speaker, it.seen) })
            }
        }
    }

    /**
     * A Sonos says it speaks AirPlay 2 and AirPlay 1 in two messages; a search that hears one must not forget the other, or it
     * would be tried the slow way (13 s) after a drop-out.
     */
    @Test fun halfAnAnswerKeepsTheOtherHalf() {
        val m = SpeakerMemory()
        m.found(listOf(airPlay(txt = mapOf("raopport" to "7011"))))
        m.found(listOf(airPlay()))
        assertEquals("7011", m.here[0].options[0].txt["raopport"])
        m.found(listOf(airPlay(port = 7012, kind = Protocol.AIRPLAY)))
        assertEquals(Protocol.AIRPLAY2 to "7012", m.here[0].options[0].let { it.protocol to it.txt["raopport"] })
    }
}

/** The one list: what it shows for this phone, headphones and speakers, whatever goes on. The same as on Windows. */
class OneListTest {
    private val buds = "A1B2C3D4E5F6"
    private val move = "02AB5C112233"
    private val here = PhoneOutput()
    private fun bt(mac: String, connected: Boolean, worn: Boolean = true) = Headset(mac, if (worn) "Buds" else "Move 2", connected, worn)
    private fun net(name: String, on: Boolean = false, state: SpeakerState = SpeakerState.OFF, ids: List<String> = listOf("airplay:$name"), peer: String? = null, doing: String? = null, problem: String? = null) =
        SpeakerView("net:$name", name, on, state, problem, 40, true, false, false, peer, doing, ids)
    private fun draw(out: PhoneOutput = here, hs: List<Headset> = emptyList(), net: List<SpeakerView> = emptyList(), going: String? = null, moving: Hub.Move? = null, owner: Peer? = null) =
        Home.draw(out, hs, moving, { owner }, net, going, 30, null, false)
    private fun text(b: Board) = b.places.joinToString("; ") { p ->
        p.name + (if (p.on) "*" else "") + (if (p.busy) "~" else "") + (p.volume?.let { " $it" } ?: "") + (p.note?.let { " ($it)" } ?: "")
    }
    private val kitchen = net("Kitchen")
    private val kitchenPlays = net("Kitchen", true, SpeakerState.PLAYING)

    @Test fun thisPhone() = assertEquals("This phone* 30; Buds; Kitchen 40", text(draw(hs = listOf(bt(buds, false)), net = listOf(kitchen))))
    @Test fun wired() = assertEquals("This phone* 30 (Wired headphones)", text(draw(PhoneOutput(wired = true))))
    @Test fun headphonesInUse() = assertEquals("This phone; Buds* 30; Kitchen 40", text(draw(PhoneOutput(true, buds), listOf(bt(buds, true)), listOf(kitchen))))
    @Test fun aSpeakerInUse() = assertEquals("This phone; Buds; Kitchen* 40", text(draw(hs = listOf(bt(buds, false)), net = listOf(kitchenPlays))))
    @Test fun connectedButNotInUse() = assertEquals("This phone; Buds (Connected); Kitchen* 40", text(draw(PhoneOutput(true, buds), listOf(bt(buds, true)), listOf(kitchenPlays))))
    @Test fun androidDoesntSayToWhich() = assertEquals("This phone; Buds* 30; Move 2 (Bluetooth)", text(draw(PhoneOutput(true), listOf(bt(move, true, false), bt(buds, true)))))
    @Test fun withoutTheBluetoothPermission() = assertEquals("This phone; Bluetooth* 30", text(draw(PhoneOutput(true))))

    @Test fun theChoiceShowsAtOnce() {
        val hs = listOf(bt(buds, false))
        assertEquals("This phone; Buds*~ (Connecting…); Kitchen", text(draw(hs = hs, net = listOf(kitchenPlays), going = "bt:$buds")))
        assertEquals("This phone* 30; Buds; Kitchen", text(draw(hs = hs, net = listOf(kitchenPlays), going = "phone")))
    }

    @Test fun headphonesOnThePc() {
        val pc = Peer("p", "Desk", "windows", mapOf(buds to true))
        val hs = listOf(bt(buds, false))
        val b = draw(hs = hs, owner = pc)
        assertEquals("This phone* 30; Buds (On Desk)", text(b))
        assertEquals("Desk", b.places[1].from)
        assertEquals("This phone* 30; Buds~ (Coming from Desk…)", text(draw(hs = hs, owner = pc, moving = Hub.Move(buds, "Coming from Desk…", false))))
        assertEquals("a quiet try stays quiet", "This phone* 30; Buds", text(draw(hs = hs, moving = Hub.Move(buds, "Connecting…", true))))
    }

    @Test fun oneSpeakerIsOneRow() {
        // The Move 2 over Bluetooth and over Wi-Fi: its two addresses differ only at the end
        val wifi = net("Living Room", ids = listOf("airplay:02:AB:5C:11:22:39"))
        val hs = listOf(bt(move, false, worn = false))
        assertEquals("This phone* 30; Living Room 40", text(draw(hs = hs, net = listOf(wifi))))
        assertEquals("This phone* 30; Move 2 (Bluetooth); Kitchen 40", text(draw(hs = hs, net = listOf(kitchen))))
        assertTrue(Home.sameDevice(move, listOf("upnp:RINCON_02AB5C11223901400")))
        assertFalse(Home.sameDevice(move, listOf("airplay:02:AB:5C:12:22:39", "cast:1234")))
    }

    @Test fun whatASpeakerIsDoing() {
        fun row(v: SpeakerView) = text(draw(net = listOf(v))).substringAfter("; ")
        assertEquals("K*~ 40 (Connecting…)", row(net("K", true, SpeakerState.CONNECTING)))
        assertEquals("K*~ 40 (Reconnecting…)", row(net("K", true, SpeakerState.RECONNECTING)))
        assertEquals("K*~ 40 (Type the code it shows)", row(net("K", true, SpeakerState.NEEDS_PIN)))
        assertEquals("K 40 (Desk plays here)", row(net("K", peer = "Desk")))
        assertEquals("K 40 (Playing YouTube)", row(net("K", doing = "YouTube")))
        assertEquals("K 40 (It's switched off)", row(net("K", problem = "It's switched off")))
    }
}

/** The list at work: taps, with real speakers and headphones behind them. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class ListAtWorkTest {
    @get:Rule val time = RealTime()

    /** Where Android plays music, moved by the test. */
    private class Sound(ctx: android.content.Context) : PhoneVolume(ctx) {
        @Volatile var level = 30
        @Volatile var at = PhoneOutput()
        override val percent get() = level
        override fun set(percent: Int) { level = percent }
        override val output get() = at
        override fun watch(changed: (() -> Unit)?) {}
    }

    private fun Home.row(id: String) = board.value.places.first { it.id == id }

    @Test fun fromSpeakersToHeadphonesAndBack() = PretendPhone("Kitchen", "Bath").use { p ->
        val air = Air()
        val buds = PretendBuds()
        val me = PretendDevice(air, "Phone", buds)
        val pc = PretendDevice(air, "Desk", buds)
        buds.on = pc
        pc.hub.headphonesChanged(0)
        val sound = Sound(androidx.test.core.app.ApplicationProvider.getApplicationContext())
        val home = Home(p.engine, sound, { me.hub }, p.scope)
        p.engine.changed = home::redraw
        me.hub.changed = { sound.at = if (buds.on === me) PhoneOutput(true, buds.mac) else PhoneOutput(); home.redraw() }
        val (kitchen, bath, b) = listOf(p.id(0), p.id(1), "bt:${buds.mac}")
        until("the list is there") { home.board.value.places.size == 4 && home.row(b).from == "Desk" }

        home.play(kitchen)
        until("the choice shows at once", 1.0) { home.row(kitchen).on && !home.row("phone").on }
        until("it plays") { home.row(kitchen).run { on && !busy } }
        home.toggle(bath)
        until("both play") { home.row(bath).run { on && !busy } && home.row(kitchen).on }
        home.setVolume(bath, 25)
        until("its slider and the speaker") { home.row(bath).volume == 25 && p.speakers[1].volume == 25 }
        assertEquals("the phone's own volume is left alone", 30, sound.level)

        // The headphones come from the PC, and the speakers play until they're here
        home.play(b)
        until("the choice shows at once", 1.0) { home.row(b).on && home.row(b).busy && !home.row(kitchen).on }
        var played = true
        until("they're here") { (buds.on === me).also { here -> if (!here) played = p.speakers.all { it.playing } } }
        assertTrue("no gap", played)
        until("the speakers stop") { p.speakers.none { it.playing } }
        until("the headphones play") { home.row(b).run { on && !busy && volume == 30 } }
        home.setVolume(b, 60)
        until("their volume is the phone's own") { sound.level == 60 }

        // Android alone can move the sound between what's connected: its own list opens for that
        var panel = 0
        home.play("phone") { panel++ }
        until("Android's list opens") { panel == 1 }
        // and to a speaker again: no list needed
        home.play(kitchen) { panel++ }
        until("the kitchen plays") { home.row(kitchen).run { on && !busy } && home.row(b).note == "Connected" }
        assertEquals(1, panel)
        // Headphones that are off: the speaker plays on
        me.hub.also { buds.on = null; buds.inCase = true; it.headphonesChanged(0) }
        until("they're gone") { home.row(b).note == null }
        home.play(b)
        until("it tries") { home.row(b).busy }
        until("it says so", 12.0) { me.lastNews.startsWith("Couldn't connect") && home.row(kitchen).on }
        assertTrue(p.speakers[0].playing)
        me.close(); pc.close(); air.close()
    }
}
