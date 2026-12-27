package dev.soundbeam

import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.core.SpeakerState
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config
import kotlin.random.Random

/** The volume keys, all the way to a speaker over the network and back. The same as KeysToSpeakerTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class KeysToSpeakerTest {
    @get:Rule val time = RealTime()

    private fun hold(echo: Long?) = PretendPhone("Move").use { p ->
        val s = p.speakers[0]
        p.store.volumes[p.id(0)] = 10
        s.echo = echo
        p.playOn(0)
        assertEquals(10, s.volume)
        Thread.sleep(300)
        val before = s.sent.size
        for (i in 0 until 14) { p.press(1); Thread.sleep(50) } // held, as Android repeats it
        until("80 ($echo): ${s.sent}") { s.volume == 80 }
        val sent = s.sent.drop(before)
        assertEquals("went back", sent.sorted(), sent)
        Thread.sleep(1200)
        assertEquals(80 to 80, p.view(0).volume to s.volume)
        assertEquals(80, p.panel)
        repeat(6) { p.press(-1) }
        until("50") { s.volume == 50 }
        Thread.sleep(900)
        assertEquals(50, p.view(0).volume)
    }

    @Test fun holdingAKeyOnASpeakerThatNeverAnswers() = hold(null)
    @Test fun holdingAKeyOnAQuickSpeaker() = hold(5)
    @Test fun holdingAKeyOnASonos() = hold(150)
    @Test fun holdingAKeyOnASlowSpeaker() = hold(600)

    @Test fun muteAndBack() = PretendPhone("Move").use { p ->
        val s = p.speakers[0]
        p.store.volumes[p.id(0)] = 45
        p.playOn(0)
        p.engine.toggleMute()
        until("muted") { s.volume == 0 }
        Thread.sleep(500)
        p.engine.toggleMute()
        until("back") { s.volume == 45 }
        p.engine.toggleMute()
        until("muted again") { s.volume == 0 }
        p.press(1) // louder while muted: back to where it was, a step up
        until("a step up") { s.volume == 50 }
        Thread.sleep(900)
        assertEquals(50, p.view(0).volume)
    }

    @Test fun severalSpeakersMoveTogether() = PretendPhone("Left", "Right").use { p ->
        p.store.volumes[p.id(0)] = 40
        p.store.volumes[p.id(1)] = 60
        p.playOn(0)
        p.engine.add(p.id(1))
        p.untilHeard(1)
        repeat(2) { p.press(1) }
        until("both louder") { p.speakers.map { it.volume } == listOf(50, 70) }
        p.engine.setMaster(40) // Android's slider
        until("both to 40 on average") { p.speakers.map { it.volume } == listOf(30, 50) }
        Thread.sleep(900)
        assertEquals(listOf(30, 50), listOf(p.view(0).volume, p.view(1).volume))
    }

    @Test fun theSpeakersOwnButtonsCountAndArentSentBack() = PretendPhone("Move").use { p ->
        val s = p.speakers[0]
        p.store.volumes[p.id(0)] = 40
        p.playOn(0)
        assertEquals("the name the phone is announced under", Engine.airPlayId, s.dacpId)
        Thread.sleep(1000)
        val before = s.sent.size
        s.press(55)
        until("55 in the list") { p.view(0).volume == 55 && p.panel == 55 }
        Thread.sleep(300)
        assertEquals(before, s.sent.size)
        p.press(1) // and the keys go on from there
        until("60") { s.volume == 60 }
    }
}

/** Choosing speakers, and what happens to the one before. The same as ChoosingTests on Windows. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class ChoosingTest {
    @get:Rule val time = RealTime()

    @Test fun theOldSpeakerPlaysUntilTheNewOneIsHeard() = PretendPhone("Kitchen", "Living room").use { p ->
        val (kitchen, living) = p.speakers
        p.playOn(0)
        until("the phone is silent") { p.quiet }
        until("sound") { kitchen.packets.get() > 40 }
        p.engine.play(p.id(1))
        assertTrue("the list shows the choice at once", p.view(1).on && !p.view(0).on)
        p.untilHeard(1)
        until("the old one stops") { !kitchen.playing }
        assertTrue("a gap: the old one stopped before the new one had sound", kitchen.lastSound >= living.firstSound)
        assertTrue(living.playing)
        assertEquals(1, kitchen.sessions.get())
        assertTrue("the phone stayed silent", p.quiet)
    }

    @Test fun aSpeakerThatRefusesLeavesTheOldOnePlaying() = PretendPhone("Kitchen", "Living room").use { p ->
        p.playOn(0)
        p.speakers[1].refuses = true
        p.engine.play(p.id(1))
        until("it says why") { p.view(1).problem != null }
        assertTrue(p.view(0).on)
        assertEquals(SpeakerState.PLAYING, p.view(0).state)
        assertFalse(p.view(1).on)
        val n = p.speakers[0].packets.get()
        until("the old one plays on") { p.speakers[0].packets.get() > n + 40 }
        assertEquals(1, p.speakers[0].sessions.get())
    }

    @Test fun changingYourMindTwiceEndsWhereYouTappedLast() = PretendPhone("Kitchen", "Living room", "Office").use { p ->
        p.speakers.forEach { it.slowMs = 40 }
        p.playOn(0)
        p.engine.play(p.id(1)); Thread.sleep(60)
        p.engine.play(p.id(2)); Thread.sleep(30)
        p.engine.play(p.id(0))
        until("only the kitchen: ${p.story}") { p.view(0).state == SpeakerState.PLAYING && !p.speakers[1].playing && !p.speakers[2].playing }
        Thread.sleep(800)
        assertEquals(listOf(true, false, false), (0..2).map { p.view(it).on })
        assertEquals(listOf(true, false, false), p.speakers.map { it.playing })
        assertEquals("it never stopped", 1, p.speakers[0].sessions.get())
    }

    @Test fun togetherAndApart() = PretendPhone("Left", "Right").use { p ->
        p.playOn(0)
        p.engine.add(p.id(1))
        p.untilHeard(1)
        Thread.sleep(300)
        assertTrue(p.speakers.all { it.playing })
        p.engine.remove(p.id(0))
        until("left stops") { !p.speakers[0].playing }
        assertTrue(p.engine.playing && p.quiet)
        p.engine.remove(p.id(1))
        until("all stops") { !p.speakers[1].playing && !p.engine.playing && !p.quiet && !p.listening }
    }

    @Test fun backToThisPhone() = PretendPhone("Kitchen").use { p ->
        p.playOn(0)
        p.engine.playHere()
        assertFalse(p.view(0).on)
        until("the kitchen stops") { !p.speakers[0].playing && !p.quiet && !p.listening }
        p.playOn(0) // and again
        assertEquals(2, p.speakers[0].sessions.get())
    }

    /** "This phone" and the speaker again before it was told to stop: the old "stop" must not silence the new playing. */
    @Test fun awayAndStraightBack() = PretendPhone("Kitchen").use { p ->
        val s = p.speakers[0]
        p.playOn(0)
        for (i in 0 until 6) {
            s.slowMs = i * 30L
            s.stopMs = 80 // as real ones do
            p.engine.playHere()
            p.playOn(0)
            Thread.sleep(250)
            assertTrue(p.story, s.playing)
        }
        assertEquals(0, s.overlaps.get())
    }

    @Test fun thePhoneIsQuietOnlyWhileASpeakerCanBeHeard() = PretendPhone("Kitchen").use { p ->
        p.speakers[0].slowMs = 100
        p.engine.play(p.id(0))
        while (p.view(0).state != SpeakerState.PLAYING) { assertFalse("silent before the speaker has sound", p.quiet); Thread.sleep(5) }
        until("quiet") { p.quiet }
        p.speakers[0].refuses = true
        p.engine.playHere()
        until("loud") { !p.quiet }
        p.engine.play(p.id(0))
        until("it says why") { p.view(0).run { !on && problem != null } && !p.engine.playing }
        assertFalse(p.quiet)
        p.speakers[0].refuses = false
        p.playOn(0)
        assertNull(p.view(0).problem)
    }

    @Test fun sayingNoToAndroidsQuestion() = PretendPhone("Kitchen").use { p ->
        p.allows = false
        p.engine.play(p.id(0))
        until("nothing is chosen") { !p.view(0).on && p.engine.notice != null }
        assertFalse(p.engine.playing || p.quiet)
        p.allows = true
        p.playOn(0)
    }

    @Test fun anotherDeviceTakesASpeakerOrSetsItsVolume() = PretendPhone("Left", "Right").use { p ->
        val ids = p.speakers.map { listOf(it.device.id) }
        p.playOn(0)
        p.engine.add(p.id(1))
        p.untilHeard(1)
        p.engine.peerSetsVolume(ids[0], 33)
        until("33") { p.speakers[0].volume == 33 }
        assertTrue(runBlocking { p.engine.peerTakes(ids[0], "PC") })
        assertFalse(p.speakers[0].playing)
        assertTrue(p.speakers[1].playing)
        assertFalse(runBlocking { p.engine.peerTakes(listOf("airplay:unknown"), "PC") })
        p.music.clear()
        assertTrue(runBlocking { p.engine.peerTakes(ids[1], "PC") })
        until("nothing plays") { !p.engine.playing && !p.speakers[1].playing }
        assertEquals("the music pauses, or it would go on out loud", "stop", p.music.first())
        assertTrue(p.engine.notice!!.contains("PC"))
    }

    @Test fun aSpeakerIsFreeAtOnceAndThePhoneStaysSilentUntilItsMusicPaused() = PretendPhone("Left", "Right").use { p ->
        val left = listOf(p.speakers[0].device.id)
        p.pauseTakes = 1_000
        p.playOn(0)
        until("the phone is silent") { p.quiet }
        val from = System.nanoTime()
        assertTrue(runBlocking { p.engine.peerTakes(left, "PC") })
        val took = (System.nanoTime() - from) / 1e9
        assertTrue("free after $took s", took < 0.7 && !p.speakers[0].playing)
        assertTrue("silent, although the music goes on for a moment", p.quiet && p.music.isEmpty())
        assertTrue(p.engine.notice!!.contains("PC"))
        until("the music has paused, and the phone's own volume is back: ${p.music}") { p.music.firstOrNull() == "stop" && !p.quiet && !p.engine.playing }
        // Another speaker chosen in that moment isn't stopped with it
        p.playOn(0)
        until("the phone is silent") { p.quiet }
        p.music.clear()
        assertTrue(runBlocking { p.engine.peerTakes(left, "PC") })
        p.engine.play(p.id(1))
        until("the music has paused") { p.music.isNotEmpty() }
        until("the phone is silent") { p.speakers[1].playing && p.quiet }
        Thread.sleep(300)
        assertTrue(p.speakers[1].playing && p.quiet)
    }

    private fun thousandQuickChoices(seed: Int) = PretendPhone("A", "B", "C").use { p ->
        p.speakers.forEach { it.stopMs = 20 }
        val r = Random(seed)
        val ids = (0..2).map(p::id)
        var longest = 0.0
        for (i in 0 until 1000) {
            val at = clock()
            val id = ids[r.nextInt(3)]
            when (r.nextInt(5)) {
                0 -> p.engine.play(id)
                1 -> p.engine.add(id)
                2 -> p.engine.remove(id)
                3 -> p.press(r.nextInt(2) * 2 - 1)
                else -> p.engine.list()
            }
            longest = maxOf(longest, clock() - at)
            if (i % 40 == 0) Thread.sleep(r.nextInt(60).toLong())
        }
        assertTrue("no call ever waits for a speaker, but one took $longest s", longest < 0.25)
        p.engine.play(ids[1])
        try { until("only B", 15.0) { p.view(1).state == SpeakerState.PLAYING && p.speakers.map { it.playing } == listOf(false, true, false) } }
        catch (e: AssertionError) { throw AssertionError("${e.message}: ${p.story}") }
        p.engine.playHere()
        until("all stop: ${p.story}") { p.speakers.none { it.playing } }
        assertTrue(p.story, p.speakers.all { it.overlaps.get() == 0 })
    }

    @Test fun aThousandQuickChoices() = thousandQuickChoices(7)
    @Test fun aThousandOthers() = thousandQuickChoices(8)
}

/** Speakers that drop out, and Wi-Fi that does. */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class DropOutTest {
    @get:Rule val time = RealTime()

    @Test fun aSpeakerThatDropsOutComesBack() = PretendPhone("Kitchen").use { p ->
        p.playOn(0)
        Thread.sleep(10_300) // a drop straight after connecting counts as a real problem
        p.speakers[0].drop()
        until("it reconnects") { p.view(0).state == SpeakerState.RECONNECTING }
        until("it's back", 12.0) { p.view(0).state == SpeakerState.PLAYING }
        assertEquals(2, p.speakers[0].sessions.get())
        assertTrue(p.quiet)
    }

    @Test fun wifiGoesAndComesBack() = PretendPhone("Kitchen", "Bath").use { p ->
        val s = p.speakers[0]
        p.store.volumes[p.id(0)] = 40
        p.playOn(0)
        until("the phone is silent") { p.quiet }
        p.wifi = false
        p.engine.networkChanged()
        p.view(0).let { assertEquals("Wi-Fi lost" to SpeakerState.RECONNECTING, it.problem to it.state) }
        assertTrue("the phone doesn't start to play out loud", p.quiet)
        // A moment later the music is paused, like on an iPhone
        until("paused") { p.music.lastOrNull() == "pause" }
        assertTrue(p.engine.notice!!.startsWith("Wi-Fi lost"))
        p.press(2) // the keys still count
        p.wifi = true
        p.engine.networkChanged()
        until("it plays again") { p.view(0).state == SpeakerState.PLAYING && p.music.last() == "resume" }
        val n = s.packets.get()
        until("with sound") { s.packets.get() > n + 40 }
        assertEquals("at the volume chosen meanwhile", 50, s.volume)
        // Gone again, and switched off meanwhile: forgotten
        p.wifi = false
        p.engine.networkChanged()
        p.engine.remove(p.id(0))
        until("nothing plays") { !p.engine.playing && !p.quiet }
        p.wifi = true
        p.engine.networkChanged()
        Thread.sleep(500)
        assertEquals(2, s.sessions.get())
        assertFalse(p.view(0).on)
    }
}
