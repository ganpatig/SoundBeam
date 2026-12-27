package dev.soundbeam

import dev.soundbeam.core.VolumeGroup
import dev.soundbeam.core.VolumeLink
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.abs
import kotlin.random.Random

/**
 * The volume keys, against speakers that behave like real ones: they take a moment for every change and then say their new
 * volume, like the Move 2 whose answers used to pull the volume back while a key was held. The same as VolumeTests.cs.
 */
class VolumeLinkTest {
    /**
     * A speaker on a made-up clock: a change reaches it after [takes], its answer comes back after [answers], and once more
     * [again] after that (seconds). Some say [onlyNewest]: nothing of a change that's already followed by another.
     */
    private class Room(val takes: Double, val answers: Double, start: Int, val again: Double? = null, val onlyNewest: Boolean = false, val scale: (Int) -> Int = { it }) {
        private var t = 0.0
        private var turns = 0
        private val due = ArrayList<Pair<Double, () -> Unit>>()
        val link = VolumeLink({ t }, start)
        var speaker = start
        val sent = ArrayList<Int>()
        val shown = ArrayList<Int>()

        fun at(time: Double, what: () -> Unit) { due += time to what }

        fun press(v: Int) {
            if (link.choose(v)) sendNext()
            shown += link.value
        }

        private fun sendNext() {
            val v = link.take()
            if (v == null) {
                at(t + VolumeLink.SETTLE + 0.05) { if (link.hearLate()) shown += link.value }
                return
            }
            sent += v
            at(t + takes) { turn(scale(v)); sendNext() }
        }

        /** The speaker's volume changes (sent there, or its own buttons), and it says so a moment later. */
        fun turn(v: Int) {
            speaker = v
            val turn = ++turns
            for (after in listOfNotNull(0.0, again)) at(t + answers + after) { if ((!onlyNewest || turn == turns) && link.hear(v)) shown += link.value }
        }

        fun run(until: Double) {
            while (true) {
                val next = due.filter { it.first <= until }.minByOrNull { it.first } ?: break
                due.remove(next)
                t = maxOf(t, next.first)
                next.second()
            }
            t = until
        }
    }

    @Test fun aHeldKeyNeverJumpsBack() {
        for ((takes, answers) in listOf(0.02 to 0.05, 0.04 to 0.25, 0.15 to 0.6, 0.5 to 1.2)) {
            val r = Room(takes, answers, 90)
            for (i in 0 until 16) r.at(1 + i * 0.05) { r.press(r.link.value - 5) }
            r.run(12.0)
            assertEquals(10, r.link.value)
            assertEquals(10, r.speaker)
            assertEquals("down, down, down: never up again on the way", r.shown.sortedDescending(), r.shown)
            assertEquals("every press counts", 16, r.shown.distinct().size)
        }
    }

    @Test fun anyMixOfPressesEndsWhereTheUserLeftIt() {
        for (seed in 0 until 3000) {
            val rnd = Random(seed)
            val off = rnd.nextInt(3) - 1 // some speakers round the volume to their own scale
            val again = if (seed % 2 == 0) null else rnd.nextDouble() * 0.5 // some say everything twice
            var want = listOf(50, 95, 5)[seed % 3] // near the ends the same value goes out again and again
            val r = Room(0.01 + rnd.nextDouble() * 0.4, 0.02 + rnd.nextDouble() * 1.5, want, again, seed % 5 == 0) { (it + if (it % 7 == 0) off else 0).coerceIn(0, 100) }
            var t = 1.0
            for (i in 0 until 40) {
                t += if (rnd.nextDouble() < 0.7) 0.05 else rnd.nextDouble() * 2
                val by = if (rnd.nextInt(2) == 0) 5 else -5
                r.at(t) {
                    assertTrue("seed $seed", abs(r.link.value - want) <= 1)
                    want = (r.link.value + by).coerceIn(0, 100)
                    r.press(want)
                }
            }
            r.run(t + 10)
            assertTrue("seed $seed", abs(r.link.value - want) <= 1 && abs(r.speaker - want) <= 1)
        }
    }

    @Test fun theSpeakersOwnButtonsAreFollowedAndNotSentBack() {
        val r = Room(0.05, 0.1, 40)
        for (i in 1..6) r.at(1 + i * 0.1) { r.turn(40 + i * 2) }
        r.run(5.0)
        assertEquals(52, r.link.value)
        assertEquals(listOf(42, 44, 46, 48, 50, 52), r.shown)
        assertTrue(r.sent.isEmpty())
    }

    @Test fun aButtonOnTheSpeakerRightAfterAKeyCounts() {
        val r = Room(0.05, 0.1, 40)
        r.at(1.0) { r.press(50) }
        r.at(1.3) { r.turn(70) } // too soon to tell from an answer: it's looked at again
        r.run(5.0)
        assertEquals(70, r.link.value)
        assertEquals(listOf(50), r.sent)
    }

    @Test fun aButtonOnTheSpeakerCountsEvenAtAVolumeItJustHad() {
        for (again in listOf(null, 0.3)) for (onlyNewest in listOf(false, true)) for (step in listOf(5, 2)) for (atTheTop in listOf(0, 5)) {
            val r = Room(0.02, 0.1, 100, again, onlyNewest)
            for (i in 0 until atTheTop) r.at(0.75 + i * 0.05) { r.press(100) } // held up, though it can't go higher
            for (i in 1..8) r.at(1 + i * 0.05) { r.press(100 - i * step) }     // held down
            r.at(2.6) { r.turn(100 - 3 * step) }                               // and then its own knob, back to a volume on the way
            r.run(6.0)
            assertEquals("$again $onlyNewest $step $atTheTop", 100 - 3 * step, r.link.value)
            assertEquals(100 - 8 * step, r.sent.last())
        }
    }

    @Test fun onlyTheNewestValueWaitsForASlowSpeaker() {
        val r = Room(0.5, 0.1, 50)
        for (i in 1..50) r.at(1 + i * 0.01) { r.press(50 + i) } // a slider pulled up in half a second
        r.run(6.0)
        assertEquals(100, r.speaker)
        assertTrue("sent ${r.sent}", r.sent.size in 2..4)
    }

    @Test fun aGroupKeepsItsBalancePastTheEnds() {
        val g = VolumeGroup()
        var v = mapOf("kitchen" to 10, "bath" to 30)
        for (i in 0 until 40) v = g.move(v, -2, i * 0.05)
        assertEquals(mapOf("kitchen" to 0, "bath" to 0), v)
        v = g.move(v, 2, 2.1) // the way back starts with the first press
        assertEquals(2, v["bath"])
        for (i in 0 until 14) v = g.move(v, 2, 2.2 + i * 0.05)
        assertEquals(mapOf("kitchen" to 10, "bath" to 30), v)
        // Someone moved one of them: that's the new balance
        v = g.move(v + ("kitchen" to 50), 10, 3.0)
        assertEquals(mapOf("kitchen" to 60, "bath" to 40), v)
    }

    @Test fun anAnswerToAnOlderQuestionSaysNothing() {
        // The speaker was asked for its volume, a key was pressed, and only then the old volume came back, even seconds later
        var t = 0.0
        val v = VolumeLink({ t })
        v.takeOver(40)
        val asked = v.changes
        assertTrue(v.choose(42))
        assertEquals(42, v.take())
        assertNull(v.take())
        t = 5.0
        assertFalse(v.hear(40, asked))
        assertEquals(42, v.value)
        assertTrue(v.hear(40, v.changes)) // asked again it still says 40: someone turned it down
        assertEquals(40, v.value)
    }
}
