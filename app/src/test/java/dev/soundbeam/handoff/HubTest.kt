package dev.soundbeam.handoff

import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.PretendPhone
import dev.soundbeam.RealTime
import dev.soundbeam.core.SpeakerState
import dev.soundbeam.until
import kotlinx.coroutines.launch
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertSame
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config

/** Two devices, and one pair of headphones that's connected to the first. */
abstract class TwoDevices {
    @get:Rule val time = RealTime()
    protected val air = Air()
    protected val buds = PretendBuds()
    protected lateinit var phone: PretendDevice
    protected lateinit var pc: PretendDevice

    /** @param pcWifi where the PC is when it's not at home (null: on no Wi-Fi) */
    protected fun home(pcWifi: String? = "home", restarts: Boolean = false) {
        phone = PretendDevice(air, "Phone", buds, restarts = restarts)
        pc = PretendDevice(air, "PC", buds)
        buds.on = phone
        phone.hub.headphonesChanged(0)
        until("they know each other") { phone.knows("PC") && pc.knows("Phone") && pc.hub.ownerOf(BUDS)?.name == "Phone" }
        if (pcWifi != "home") {
            Thread.sleep(700) // what they still had to say has arrived; Android tells of a new network about a second late
            pc.radio.move(pcWifi)
            phone.radio.move("home")
            until("they've lost each other") { !phone.knows("PC") && !pc.knows("Phone") }
        }
    }

    @After fun close() {
        if (::phone.isInitialized) { phone.close(); pc.close() }
        air.close()
    }
}

/** Headphones follow you: press play and they come. The same as HeadphonesFollowTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class HeadphonesFollowTest : TwoDevices() {
    @Test fun pressPlayAndTheyCome() {
        home()
        phone.play()
        assertTrue(took("on the PC", 1.0, { pc.play() }) { buds.on === pc } < 1)
        assertFalse(phone.playing)
        assertFalse("it paused before it let go", phone.playedOutLoud)
        assertTrue(pc.playing)
        until("the phone knows") { phone.hub.ownerOf(BUDS)?.name == "PC" }
        until("both say so") { pc.lastNews == "Buds: Now on this phone" && phone.lastNews == "Buds: Now on PC. Tap to take them back." }
        // and back, by pressing play on the phone
        Thread.sleep(1_100) // what starts in the first moment may be an app that carries on by itself
        assertTrue(took("on the phone", 1.0, { phone.play() }) { buds.on === phone } < 1)
        assertFalse(pc.playing || pc.playedOutLoud)
        Thread.sleep(600)
        assertSame(phone, buds.on)
        assertEquals(2, buds.connects.get())
    }

    /** Most phones: Android only lets go of headphones, or takes them, when Bluetooth goes off and on. */
    @Test fun withAPhoneThatHasToRestartBluetooth() {
        home(restarts = true)
        phone.play()
        assertTrue(took("on the PC", 3.0, { pc.play() }) { buds.on === pc } < 2)
        assertFalse("it paused before Bluetooth went off", phone.playing || phone.playedOutLoud)
        until("Bluetooth is on again") { phone.radio.bluetooth && phone.hub.moving == null }
        Thread.sleep(1_000)
        assertSame("they don't jump back when Bluetooth is on again", pc, buds.on)
        Thread.sleep(500)
        assertTrue(took("on the phone", 4.0, { phone.play() }) { buds.on === phone } < 3)
        assertFalse(pc.playing || pc.playedOutLoud)
        until("all is quiet") { phone.hub.moving == null && phone.radio.bluetooth }
        assertEquals("one restart to give them, one to take them", 2, phone.restartsDone.get())
    }

    /** The computer takes them, and you want them back at once: play, a moment later, while Bluetooth is still coming back. */
    @Test fun pressPlayAgainRightAwayAndTheyComeBack() {
        home(restarts = true)
        phone.play()
        pc.play()
        until("on the PC") { buds.on === pc }
        Thread.sleep(1_200)
        assertTrue(took("on the phone", 6.0, { phone.play() }) { buds.on === phone } < 4)
        assertFalse(pc.playing || pc.playedOutLoud)
        until("all is quiet") { phone.hub.moving == null && phone.radio.bluetooth }
        Thread.sleep(500)
        assertSame(phone, buds.on)
    }

    @Test fun aCallKeepsThemUnlessYouInsist() {
        home()
        phone.hub.setCall(true)
        pc.play()
        until("it says why") { pc.lastNews.startsWith("Phone is on a call") }
        Thread.sleep(300)
        assertSame(phone, buds.on)
        val mac = pc.news.last().take!! // a tap on it
        pc.scope.launch { pc.hub.bring(mac) }
        until("they come") { buds.on === pc }
    }

    @Test fun aCallTakesThem() {
        home()
        pc.take(BUDS)
        pc.play()
        phone.hub.setCall(true)
        until("on the phone") { buds.on === phone }
        assertFalse(pc.playing)
    }

    @Test fun lostMessagesOnlyCostAMoment() {
        home()
        air.loses = { _, n -> n % 2 == 0 } // every other message of each kind
        assertTrue(took("on the PC", 3.0, { pc.play() }) { buds.on === pc } < 3)
        until("the phone knows") { phone.hub.ownerOf(BUDS)?.name == "PC" }
    }

    @Test fun aDeviceThatDoesntAnswerIsNotWaitedForLong() {
        home()
        phone.radio.asleep = true
        buds.on = null // switched off, or out of reach
        assertTrue(took("on the PC", 3.0, { pc.play() }) { buds.on === pc } < 2.5)
    }

    @Test fun whatWasPausedDoesntTakeThemStraightBack() {
        home()
        phone.play()
        pc.play()
        until("on the PC") { buds.on === pc }
        phone.play() // some apps start again by themselves when the sound changes places
        Thread.sleep(800)
        assertSame(pc, buds.on)
    }

    @Test fun bothPressPlayAtOnce() {
        home()
        pc.scope.launch { pc.play() }
        phone.scope.launch { phone.play() }
        Thread.sleep(2_500)
        val on = buds.on
        assertNotNull(on)
        val connects = buds.connects.get()
        Thread.sleep(1_500)
        assertSame("no tug of war", on, buds.on)
        assertEquals(connects, buds.connects.get())
    }
}

/** When headphones stay where they are, and what happens by hand. The same as HeadphonesStayTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class HeadphonesStayTest : TwoDevices() {
    @Test fun offMeansOff() {
        home()
        pc.follows = false
        pc.play()
        Thread.sleep(700)
        assertSame(phone, buds.on)
        pc.take(BUDS) // by hand it still works
        assertSame(pc, buds.on)
    }

    @Test fun soundOnSpeakersIsNoReasonToMove() {
        home()
        pc.onSpeakers = true
        pc.play()
        Thread.sleep(700)
        assertSame(phone, buds.on)
    }

    @Test fun aLoudspeakerNeverFollows() {
        val speaker = PretendBuds("A1B2C3D4E5A7", "Speaker", worn = false)
        phone = PretendDevice(air, "Phone", speaker)
        pc = PretendDevice(air, "PC", speaker)
        speaker.on = phone
        phone.hub.headphonesChanged(0)
        until("the PC knows") { pc.hub.ownerOf(speaker.mac)?.name == "Phone" }
        pc.play()
        Thread.sleep(600)
        assertSame(phone, speaker.on)
        pc.take(speaker.mac) // choosing it in the list moves it
        assertSame(pc, speaker.on)
    }

    @Test fun inTheirCaseNobodyIsBothered() {
        phone = PretendDevice(air, "Phone")
        pc = PretendDevice(air, "PC", buds)
        buds.inCase = true
        until("it has its list") { pc.hub.headsets.size == 1 }
        pc.play()
        Thread.sleep(1_500)
        assertTrue(pc.news.isEmpty())
        assertNull(pc.hub.moving)
        // Out of the case while it plays: they say so, and connect
        assertEquals(listOf(BUDS), pc.radio.watched)
        buds.inCase = false
        pc.radio.headsetWakes(BUDS)
        until("they connect") { buds.on === pc }
        assertEquals(listOf(BUDS), pc.announcing)
    }

    @Test fun aFailureSaysWhatToDo() {
        phone = PretendDevice(air, "Phone")
        pc = PretendDevice(air, "PC", buds)
        buds.inCase = true
        until("it has its list") { pc.hub.headsets.size == 1 }
        pc.take(BUDS, works = false)
        assertEquals("Couldn't connect Buds: Take them out of their case, then tap to try again.", pc.lastNews)
    }

    @Test fun nothingIsSentWhileNothingHappens() {
        home()
        Thread.sleep(2_600)
        val before = air.messages.get()
        Thread.sleep(4_000)
        assertEquals(before, air.messages.get())
        assertFalse("on the same Wi-Fi Bluetooth isn't needed", phone.radio.listening || pc.radio.listening)
    }

    @Test fun aDeviceThatLeavesIsNoticed() {
        home()
        phone.close()
        until("it's away", 1.0) { !pc.knows("Phone") }
        assertTrue("still one of your devices", pc.hub.peers().any { it.name == "Phone" && !it.here })
        pc.hub.forget("id-Phone")
        assertTrue(pc.hub.peers().isEmpty())
    }

    @Test fun anotherCodeHearsNothing() {
        pc = PretendDevice(air, "PC")
        phone = PretendDevice(air, "Phone")
        val stranger = air.join("id-stranger", "AAAA-BBBB-CCCC")
        var heard = 0
        stranger.received = { _, _ -> heard++ }
        until("the two know each other") { pc.knows("Phone") && phone.knows("PC") }
        stranger.tell(org.json.JSONObject().put("type", "hello").put("name", "Stranger").put("ask", true), nearby = true)
        pc.hub.ask()
        Thread.sleep(500)
        assertEquals(0, heard)
        assertEquals(listOf("Phone"), pc.hub.peers().map { it.name })
    }

    @Test fun aNewPairCodeStartsAfresh() {
        pc = PretendDevice(air, "PC")
        phone = PretendDevice(air, "Phone")
        until("the two know each other") { pc.knows("Phone") && phone.knows("PC") }
        phone.hub.codeChanged("AAAA-BBBB-CCCC")
        until("the old one is forgotten") { phone.hub.peers().isEmpty() }
        pc.hub.ask()
        Thread.sleep(400)
        assertTrue("and stays so", phone.hub.peers().isEmpty())
        pc.hub.codeChanged("AAAA-BBBB-CCCC") // typed there too
        until("they know each other again") { pc.knows("Phone") && phone.knows("PC") }
    }
}

/** Headphones between devices that don't share a Wi-Fi: over Bluetooth. The same as OverBluetoothTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class OverBluetoothTest : TwoDevices() {
    private fun overBluetooth(lossy: Boolean, restarts: Boolean) {
        home(pcWifi = null, restarts = restarts)
        until("the phone listens: it has headphones that the other, somewhere else, may want") { phone.radio.listening }
        assertFalse("and the PC has nothing to give", pc.radio.listening)
        if (lossy) air.loses = { _, n -> n % 2 == 0 }
        phone.play()
        pc.play()
        until("on the PC", 12.0) { buds.on === pc }
        assertFalse(phone.playing || phone.playedOutLoud)
        assertTrue(air.beacons.get() > 0)
        until("all is quiet", 12.0) { phone.hub.moving == null && pc.hub.moving == null && phone.radio.bluetooth }
        assertSame(pc, buds.on)
    }

    @Test fun theyComeOverBluetoothToo() = overBluetooth(lossy = false, restarts = false)
    @Test fun evenWithLostMessages() = overBluetooth(lossy = true, restarts = false)
}

/** The same with a phone that has to switch Bluetooth off to let go, and one that left. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class HeadphonesNearbyTest : TwoDevices() {
    @Test fun evenWithAPhoneThatHasToRestartBluetooth() {
        home(pcWifi = null, restarts = true)
        until("the phone listens") { phone.radio.listening }
        phone.play()
        pc.play()
        until("on the PC", 12.0) { buds.on === pc }
        assertFalse("it paused before Bluetooth went off", phone.playing || phone.playedOutLoud)
        until("Bluetooth is on again", 12.0) { phone.hub.moving == null && phone.radio.bluetooth }
        Thread.sleep(1_000)
        assertSame(pc, buds.on)
    }

    @Test fun thePhoneLeftTheWifiWithoutAWord() {
        home()
        Thread.sleep(700) // what was still in the air has arrived
        phone.radio.move("cellular") // it notices, the PC can't
        until("the phone listens") { phone.radio.listening }
        assertTrue(pc.knows("Phone"))
        phone.play()
        pc.play()
        until("on the PC", 12.0) { buds.on === pc }
        assertFalse(phone.playedOutLoud)
        assertFalse(pc.knows("Phone"))
    }

    @Test fun aCallKeepsThemThereToo() {
        home(pcWifi = "office")
        until("the phone listens") { phone.radio.listening }
        phone.hub.setCall(true)
        pc.play()
        until("it says why", 10.0) { pc.lastNews.startsWith("Phone is on a call") }
        assertSame(phone, buds.on)
    }
}

/** Network speakers between two devices. The same as SpeakersBetweenDevicesTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class SpeakersBetweenDevicesTest {
    @get:Rule val time = RealTime()

    private class Side(air: Air, name: String, val phone: PretendPhone) {
        val hub = Hub(object : HubSettings {
            override val name = name
            override val follow = false
            override val headset: String? = null
            override val announcing = emptySet<String>()
            override fun addAnnouncing(mac: String) {}
        }, air.join("id-$name"), object : Headphones {
            override fun list() = emptyList<Headset>()
            override suspend fun connect(mac: String) = false
            override suspend fun disconnect(mac: String) = false
            override val onlyByRestart = true
            override suspend fun off() = false
            override suspend fun on(mac: String?) = false
            override suspend fun pauseMusic() {}
        }, KnownPeers({ null }, {}), phone.scope).also { h ->
            h.speakers = phone.engine
            phone.engine.peers = h
            phone.engine.changed = h::speakersChanged
        }
    }

    private fun two(what: (PretendPhone, Side, PretendPhone, Side) -> Unit) {
        val air = Air()
        PretendPhone("Kitchen", "Living room").use { a ->
            PretendPhone(a).use { b ->
                val (ha, hb) = Side(air, "Desk", a) to Side(air, "Phone", b)
                until("they know each other") { ha.hub.peers().any { it.here } && hb.hub.peers().any { it.here } }
                what(a, ha, b, hb)
                ha.hub.close(); hb.hub.close()
            }
        }
        air.close()
    }

    @Test fun eachSeesAndControlsWhatTheOtherPlays() = two { a, _, b, hb ->
        val s = a.speakers[0]
        a.playOn(0)
        until("the other sees it") { b.view(0).peerName == "Desk" }
        assertFalse(b.view(0).on)
        assertNull(b.view(1).peerName)
        until("with its volume") { b.view(0).volume == a.view(0).volume }
        for (v in 20..64 step 4) {
            b.engine.setVolume(b.id(0), v)
            assertEquals("the slider stays under the finger", v, b.view(0).volume)
            Thread.sleep(20)
        }
        until("64 everywhere") { s.volume == 64 && a.view(0).volume == 64 }
        Thread.sleep(1200)
        assertEquals(listOf(64, 64, 64), listOf(s.volume, a.view(0).volume, b.view(0).volume))
        // The keys of the one that plays show on the other too, while its list is open
        hb.hub.watch(true)
        Thread.sleep(200)
        a.press(1)
        until("69 on the other") { b.view(0).volume == 69 }
    }

    @Test fun playingThereMovesItHere() = two { a, _, b, _ ->
        a.playOn(0)
        until("the other sees it") { b.view(0).peerName == "Desk" }
        b.playOn(0)
        until("the first stops") { !a.engine.playing }
        assertFalse(a.view(0).on)
        assertTrue(a.engine.notice!!.contains("Phone"))
        until("both know") { a.view(0).peerName == "Phone" && b.view(0).peerName == null }
        assertEquals("one after the other, never both at once", 2 to 0, a.speakers[0].sessions.get() to a.speakers[0].overlaps.get())
        // and back
        a.playOn(0)
        until("the other stops") { !b.engine.playing && b.view(0).peerName == "Desk" }
    }

    @Test fun oneOfTwoSpeakersMoves() = two { a, _, b, _ ->
        a.playOn(0)
        a.engine.add(a.id(1))
        a.untilHeard(1)
        until("the other sees both") { b.view(1).peerName == "Desk" }
        b.playOn(1)
        until("the first lets go of it") { !a.view(1).on }
        assertTrue("and its other speaker goes on", a.view(0).on && a.engine.playing && a.view(0).state == SpeakerState.PLAYING)
    }
}
