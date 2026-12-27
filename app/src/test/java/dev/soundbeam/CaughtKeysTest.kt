package dev.soundbeam

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.random.Random

/** Counting key presses from what Android reports late, or leaves out, with a model of how Android treats its own volume. */
class CaughtKeysTest {
    /**
     * How fast it is, in ms.
     * @param report how long a report takes to arrive  @param call how long each call of the app takes
     * @param press how long Android takes for a press: it reads the volume, and writes the new one whatever happened in between
     */
    private class Speed(val name: String, val report: IntRange, val call: IntRange, val press: IntRange) {
        /** The last press is answered by then: a press, its report, and the calls of the answer before. */
        val stops get() = press.last + report.last + 2 * call.last
    }
    private val usual = Speed("usual", 2..25, 0..2, 0..1)
    /** Its reports come late. */
    private val slow = Speed("slow", 20..250, 2..15, 0..8)
    /** Everything takes so long that a held key repeats in the middle of it. */
    private val busy = Speed("busy", 5..60, 5..60, 0..25)

    /** Time is made up: keys are pressed at their moments, also while the app is in the middle of something. */
    private class Android(val speed: Speed, val held: Int, val leftOut: Double, val rnd: Random) {
        private class Report(val at: Double, val from: Int, val to: Int)
        private class Press(val at: Double, val to: Int)
        private var now = 0.0
        private var index = held
        private val keys = ArrayDeque<Pair<Double, Int>>()
        private var press: Press? = null
        private val reports = ArrayList<Report>()
        private var delivered = 0.0
        private var done = 0
        /** Presses that changed nothing, because the volume was at zero already. Android reports nothing then. */
        var unseen = 0
            private set

        private fun pick(r: IntRange) = r.first + rnd.nextDouble() * (r.last - r.first)
        private fun change(to: Int) {
            if (to == index) return
            val at = maxOf(delivered, now + pick(speed.report)).also { delivered = it } // in order
            // Only the newest of those that wait
            if (reports.isNotEmpty() && rnd.nextDouble() < leftOut) reports[reports.size - 1] = Report(reports.last().at, index, to) else reports += Report(at, index, to)
            index = to
        }
        private fun next() = press?.at ?: keys.firstOrNull()?.first ?: Double.MAX_VALUE
        private fun go(until: Double) {
            while (next() <= until) {
                now = maxOf(now, next())
                val p = press
                if (p == null) {
                    val d = keys.removeFirst().second
                    press = Press(now + pick(speed.press), (index + d).coerceIn(0, 15))
                } else {
                    press = null
                    done++
                    if (p.to == index) unseen++ else change(p.to)
                }
            }
            now = maxOf(now, until)
        }
        private fun call() = go(now + pick(speed.call))
        private fun putBack() { call(); change(held) }

        /** All of [presses] go the same way. How many of them were counted? */
        fun run(presses: List<Pair<Double, Int>>): Int {
            keys += presses
            val (last, way) = presses.last()
            var steps = 0
            val counter = CaughtKeys().also { it.hold(held) }
            while (next() < Double.MAX_VALUE || reports.isNotEmpty()) {
                if (next() <= (reports.firstOrNull()?.at ?: Double.MAX_VALUE)) { go(next()); continue }
                go(reports[0].at)
                val pressed = done
                val began = now
                var due = false
                while (reports.isNotEmpty() && reports[0].at <= now) reports.removeAt(0).let { due = counter.report(it.from, it.to, now.toLong()) }
                if (!due) continue
                val n = counter.answer(::putBack) * way
                if (n == 0) continue
                steps += n
                call() // the panel
                assertTrue("$steps counted, but only $pressed pressed", n > 0 && steps <= pressed) // not even for a moment
                assertTrue("${(began - last).toInt()} ms after the last press it still moves", began - last <= speed.stops)
            }
            assertEquals("it's put back in the end", held, index)
            return steps
        }
    }

    private fun held(n: Int, way: Int) = List(n) { (if (it == 0) 0.0 else 350.0 + it * 50) to way }
    private fun pressed(n: Int, way: Int, rnd: Random): List<Pair<Double, Int>> { var t = 0.0; return List(n) { t += 90 + rnd.nextDouble() * 200; t to way } }

    /**
     * Runs it often: never too many, and at most [lost] of 1000 presses may be missed that Android reported, and [unseen] others.
     * @param leftOut how often it only delivers the newest of the reports that wait
     */
    private fun often(speed: Speed, leftOut: Double, lost: Int, unseen: Int = 0, held: Int = 2, keys: (Random) -> List<Pair<Double, Int>>) {
        var made = 0
        var missed = 0
        var never = 0
        for (seed in 1..3000) {
            val rnd = Random(seed)
            val phone = Android(speed, held, leftOut, rnd)
            val k = keys(rnd)
            val steps = phone.run(k)
            made += k.size
            missed += maxOf(0, k.size - steps - phone.unseen)
            never += phone.unseen
        }
        val what = "${speed.name} phone, at $held, ${(leftOut * 100).toInt()}% left out: of 1000 presses ${missed * 1000 / made} missed, ${never * 1000L / made} never reported"
        println(what)
        assertTrue(what, missed * 1000L <= lost.toLong() * made && never * 1000L <= unseen.toLong() * made)
    }

    @Test fun onAPhoneNoPressIsLost() {
        for (held in 1..2) for (leftOut in listOf(0.0, 0.33, 1.0)) {
            often(usual, leftOut, 0, held = held) { held(12, 1) }
            often(usual, leftOut, 0, held = held) { held(12, -1) }
            often(usual, leftOut, 0, held = held) { pressed(6, if (it.nextBoolean()) 1 else -1, it) }
        }
    }

    /** An app that plays gets every report, late or not. */
    @Test fun aSlowOrBusyPhoneLosesNoPressThatItReports() {
        for (s in listOf(slow, busy)) {
            often(s, 0.0, 0) { held(12, 1) }
            often(s, 0.0, 0) { pressed(6, 1, it) }
        }
        // Down: at zero after two presses, until they're put back
        often(busy, 0.0, 0, 200) { held(12, -1) }
        often(slow, 0.0, 0, 450) { held(12, -1) }
        often(busy, 0.0, 0, 1) { pressed(6, -1, it) }
        often(slow, 0.0, 0, 20) { pressed(6, -1, it) }
        // And after one
        often(busy, 0.0, 0, 500, held = 1) { held(12, -1) }
        often(slow, 0.0, 0, 700, held = 1) { held(12, -1) }
    }

    /** Then the speaker may stay behind the finger, but it never runs ahead of it. */
    @Test fun aBusyPhoneThatLeavesReportsOut() {
        for (s in listOf(slow, busy)) for (leftOut in listOf(0.33, 1.0)) {
            often(s, leftOut, 400) { held(12, 1) }
            often(s, leftOut, 90) { pressed(6, 1, it) }
        }
    }

    private var backs = 0
    private var time = 0L
    private fun CaughtKeys.report(from: Int, to: Int) = report(from, to, time)
    /** Each report is answered before the next one comes. */
    private fun CaughtKeys.of(vararg reports: Pair<Int, Int>, every: Long = 50) = reports.map { (from, to) -> time += every; if (report(from, to)) answer { backs++ } else 0 }

    @Test fun whatAndroidReportsAboutPuttingItBackIsNoPress() {
        // The first: it was put there when the speaker began to play
        assertEquals(listOf(0, -1, 0, -1), CaughtKeys().of(7 to 1, 1 to 0, 0 to 1, 1 to 0))
        assertEquals(2, backs)
    }

    @Test fun reportsThatWaitAreAnsweredTogether() {
        val c = CaughtKeys()
        for (v in 1..4) assertTrue(c.report(v, v + 1))
        assertEquals(4, c.answer { backs++ })
        assertEquals(1, backs)
        assertEquals(listOf(0, 1), c.of(5 to 1, 1 to 2))
    }

    /** The report about a press came too late: it had been put back by then, with the press before. */
    @Test fun itIsPutBackOnlyWhenItIsAway() {
        val c = CaughtKeys()
        c.report(1, 2); assertTrue(c.report(2, 1))
        assertEquals(1, c.answer { backs++ })
        assertEquals(0, backs)
    }

    /** As seen on Android 15: the press had read 2, and wrote 3 after it was put back. */
    @Test fun aPressInTheMiddleOfPuttingItBackIsOnePress() =
        assertEquals(listOf(1, 0, 1, 1, 0), CaughtKeys().of(1 to 2, 2 to 1, 1 to 3, 3 to 4, 4 to 1))

    @Test fun aPressReportedTwiceIsOnePress() {
        assertEquals(listOf(1, 0, 0, 0), CaughtKeys().of(1 to 2, 1 to 2, 2 to 1, 2 to 1, every = 2))
        // But not when it was put back in between, and Android left that report out
        assertEquals(listOf(1, 1), CaughtKeys().of(1 to 2, 1 to 2))
    }

    @Test fun headphonesThatComeWithTheirOwnVolumeAreNoPress() {
        val c = CaughtKeys()
        assertEquals(listOf(1, 0), c.of(1 to 2, 2 to 1))
        c.hold(2)
        assertEquals(listOf(0, -1, 0), c.of(9 to 2, 2 to 1, 1 to 2))
    }
}
