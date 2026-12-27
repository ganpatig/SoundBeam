package dev.soundbeam

import dev.soundbeam.live.LiveBuffer
import dev.soundbeam.live.Pace
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.sin
import kotlin.random.Random

/** The listening phone's reserve, with a network, a sender and an output that exist only on paper: minutes pass in no time. */
class LiveBufferTest {
    /**
     * A film's sound on its way. The sound is a ramp, so every sample played tells which one it was, and with that how long
     * ago it was sent.
     *
     * [late]: how long a block sent at a given time takes (ms), on top of 3 ms. [drift]: how much faster the output's clock runs.
     */
    private class Trip(val rate: Int = 48_000, outRate: Int = 48_000, val blockMs: Int = 10, val drift: Double = 0.0, val late: (Double) -> Double = { 0.0 }) {
        var ms = 0.0
        val buffer = LiveBuffer(rate, 2) { ms.toLong() }.also { it.playAt(outRate) }
        private val step = 5.0 / (1 + drift)
        private val n = outRate / 200
        private val out = ShortArray(n * 2)
        private var seq = 0L
        private var sent = 0L // frames
        private val air = ArrayDeque<Triple<Double, Long, ShortArray>>()
        private var turnAt = 0.0
        private var blockAt = blockMs.toDouble()
        var lose: (Long) -> Boolean = { false }
        var paused = false
        val delays = ArrayList<Double>()
        var silentMs = 0.0

        private fun value(frame: Long) = (frame % PERIOD - PERIOD / 2).toInt()

        fun run(seconds: Double) {
            delays.clear()
            silentMs = 0.0
            val end = ms + seconds * 1000
            while (ms < end) {
                val next = minOf(turnAt, blockAt)
                ms = next
                if (blockAt <= next) {
                    // The block's last frame is taken right now
                    if (!paused) {
                        val frames = rate * blockMs / 1000
                        val parts = (frames + 255) / 256
                        for (p in 0 until parts) {
                            val k = frames / parts
                            val pcm = ShortArray(k * 2) { value(sent + it / 2).toShort() }
                            sent += k
                            if (!lose(seq)) air.addLast(Triple(maxOf(ms + 3 + late(ms), air.lastOrNull()?.first ?: 0.0), seq, pcm))
                            seq++
                        }
                    } else sent += rate * blockMs / 1000
                    blockAt += blockMs
                }
                if (turnAt <= next) {
                    while (air.isNotEmpty() && air.first().first <= ms) air.removeFirst().let { buffer.push(it.second, it.third) }
                    buffer.read(out, n)
                    for (i in 0 until n) {
                        val v = out[2 * i].toInt()
                        if (v != out[2 * i + 1].toInt()) throw AssertionError("left and right belong together: $v ${out[2 * i + 1]}")
                    }
                    val mid = out[n].toInt() // n/2 frames in
                    if (out.all { it.toInt() == 0 }) silentMs += step
                    else if (abs(mid) < PERIOD / 2 - 2_000 && abs(mid) > 200) {
                        // The newest sound with this value that has been sent already
                        val now = (ms / 1000 * rate).toLong()
                        val phase = mid + PERIOD / 2
                        val d = Math.floorMod(now - phase, PERIOD.toLong())
                        delays += d * 1000.0 / rate
                    }
                    turnAt += step
                }
            }
        }

        val delay get() = delays.sorted()[delays.size / 2]

        companion object { const val PERIOD = 60_000 }
    }

    @Test fun goodWifiNeedsTwentyMilliseconds() {
        val r = Random(1)
        val t = Trip(late = { r.nextDouble(3.0) })
        t.run(20.0)
        t.run(60.0)
        println("good Wi-Fi: heard ${"%.1f".format(t.delay)} ms after it was sent, waits ${t.buffer.waits()}")
        assertEquals(0, t.buffer.gaps)
        assertEquals(0.0, t.silentMs, 0.0)
        assertTrue("${t.delay}", t.delay < 30) // 10 of them are the block it comes in, 3 the way
    }

    /** Every few seconds the Wi-Fi holds everything up for a moment: that may be heard once, not again and again. */
    @Test fun roughWifiIsLearnedOnce() {
        val t = Trip(late = { ms -> if (ms % 7_000 < 40) 40 - ms % 7_000 else 0.0 })
        t.run(20.0)
        val before = t.buffer.gaps
        t.run(120.0)
        println("rough Wi-Fi: $before gaps at first, then ${t.buffer.gaps - before}, heard after ${"%.1f".format(t.delay)} ms")
        assertTrue("$before", before <= 2)
        assertEquals(before, t.buffer.gaps)
        assertTrue("${t.delay}", t.delay < 60)
    }

    /** The Wi-Fi looks for other networks once: not worth holding all of the film's sound back for. */
    @Test fun oneLongHiccupIsForgotten() {
        val t = Trip(late = { ms -> if (ms in 30_000.0..30_120.0) 30_120 - ms else 0.0 })
        t.run(20.0)
        t.run(9.0)
        val usual = t.delay
        t.run(10.0)
        assertEquals(1, t.buffer.gaps)
        assertTrue("${t.silentMs}", t.silentMs < 160)
        t.run(20.0)
        println("one long hiccup: heard after ${"%.1f".format(usual)} ms before, ${"%.1f".format(t.delay)} ms after")
        assertEquals(usual, t.delay, 5.1)
    }

    /** A Wi-Fi that sleeps between beacons brings everything a tenth of a second at a time. */
    @Test fun burstsAreMadeUpFor() {
        val t = Trip(late = { ms -> 102 - ms % 102 })
        t.run(15.0)
        val before = t.buffer.gaps
        t.run(60.0)
        println("bursts: $before gaps at first, then ${t.buffer.gaps - before}, heard after ${"%.1f".format(t.delay)} ms")
        assertTrue("$before", before <= 3)
        assertEquals(before, t.buffer.gaps)
        assertTrue("${t.delay}", t.delay < 170)
    }

    /** No two devices' clocks run alike: over a whole film that would add up to more than a second. */
    @Test fun differentClocksDontAddUp() {
        for (drift in listOf(200e-6, -200e-6)) {
            val r = Random(2)
            val t = Trip(drift = drift, late = { r.nextDouble(4.0) })
            t.run(20.0)
            t.run(20.0)
            val first = t.delay
            repeat(8) { t.run(100.0) } // 160 ms apart by then, if nobody did anything about it
            println("clocks ${drift * 1e6} ppm apart: ${"%.1f".format(first)} ms at first, ${"%.1f".format(t.delay)} ms later")
            assertEquals(0, t.buffer.gaps)
            assertEquals(first, t.delay, 5.0)
        }
    }

    /** The picture waits for the other device's headphones: then so does the sound. */
    @Test fun waitsAsLongAsThePicture() {
        val t = Trip()
        t.buffer.wish = 150.0
        t.run(10.0)
        assertEquals(0, t.buffer.gaps)
        // The last frame of a block has just been taken when it's sent, its first one a block earlier
        assertEquals(153.0, t.delay, 8.0)
        t.buffer.wish = 180.0 // a little more: glides there
        t.run(2.0)
        assertTrue("${t.buffer.speed}", t.buffer.speed < 1)
        t.run(15.0)
        t.run(5.0)
        assertEquals(183.0, t.delay, 8.0)
        t.buffer.wish = 0.0 // those headphones are gone: as soon as possible
        t.run(12.0)
        t.run(5.0)
        println("the picture stopped waiting: heard after ${"%.1f".format(t.delay)} ms")
        assertTrue("${t.delay}", t.delay < 30)
        assertEquals(0, t.buffer.gaps)
        assertEquals(0.0, t.silentMs, 0.0)
    }

    @Test fun lostPacketsLeaveNoHole() {
        val r = Random(3)
        val t = Trip()
        t.lose = { r.nextInt(100) < 2 }
        t.run(60.0)
        assertEquals(0, t.buffer.gaps)
        assertEquals(0.0, t.silentMs, 60.0) // before it began
        t.run(10.0)
        assertEquals(0.0, t.silentMs, 0.0)
        println("2 % lost: heard after ${"%.1f".format(t.delay)} ms")
    }

    /** Neither a hole that's filled, nor one that's too long for it, nor a gap makes a click: that would be louder than the film. */
    @Test fun nothingClicks() {
        val rate = 48_000
        var ms = 0L
        val b = LiveBuffer(rate, 2) { ms }
        b.playAt(rate)
        val r = Random(6)
        val out = ShortArray(480)
        var at = 0L
        var seq = 0L
        var last = 0
        var worst = 0
        fun block(send: Boolean) {
            val pcm = ShortArray(480) { i -> (10_000 * sin(2 * PI * 300 * (at + i / 2) / rate)).toInt().toShort() }
            at += 240
            if (send) b.push(seq, pcm)
            seq++
        }
        fun turn() {
            b.read(out, 240)
            for (i in 0 until 240) { worst = maxOf(worst, abs(out[2 * i] - last)); last = out[2 * i].toInt() }
            ms += 5
        }
        repeat(200) { block(true); turn() }
        val plain = worst
        repeat(2_000) { block(r.nextInt(100) >= 5); turn() } // single ones
        repeat(20) { repeat(100) { block(it > r.nextInt(1, 40)); turn() } } // many in a row
        repeat(20) { // late, all at once
            val held = r.nextInt(4, 30)
            repeat(held) { turn() }
            repeat(held) { block(true) }
            repeat(200) { block(true); turn() }
        }
        println("biggest step from one sample to the next: $plain without trouble, $worst with it, ${b.gaps} gaps")
        assertTrue("$worst", worst < plain + 250)
    }

    /** A paused film sends nothing for a while. That's no trouble with the Wi-Fi, so nothing changes. */
    @Test fun aPauseIsNoGap() {
        val rate = 48_000
        var ms = 0L
        val b = LiveBuffer(rate, 2) { ms }
        b.playAt(rate)
        val out = ShortArray(480)
        var seq = 0L
        fun film(seconds: Double, amp: Int) {
            repeat((seconds * 100).toInt()) {
                repeat(2) { b.push(seq++, ShortArray(480) { i -> (amp * sin(2 * PI * 300 * i / 480)).toInt().toShort() }) }
                repeat(2) { b.read(out, 240); ms += 5 }
            }
        }
        film(15.0, 8000)
        val usual = b.waits()!!
        repeat(5) {
            film(1.0, 0)
            repeat(200) { b.read(out, 240); ms += 5; assertTrue(out.all { it.toInt() == 0 }) }
            film(6.0, 8000)
            assertEquals(0, b.gaps)
        }
        assertEquals(usual, b.waits()!!, 6.0)
    }

    /** 44.1 kHz from a phone, 48 kHz out: the same tone, clean and as loud. */
    @Test fun theToneStaysTheSame() {
        for ((rate, outRate) in listOf(44_100 to 48_000, 48_000 to 48_000, 48_000 to 44_100, 96_000 to 48_000)) {
            var ms = 0.0
            val b = LiveBuffer(rate, 2) { ms.toLong() }
            b.playAt(outRate)
            var at = 0L
            var seq = 0L
            val n = outRate / 100
            val out = ShortArray(n * 2)
            val heard = ArrayList<Double>()
            repeat(3_000) { k ->
                b.push(seq++, ShortArray(rate / 100 * 2) { i -> (12_000 * sin(2 * PI * 1000 * (at + i / 2) / rate)).toInt().toShort() })
                at += rate / 100
                b.read(out, n)
                if (k >= 2_950) for (i in 0 until n) heard += out[2 * i].toDouble()
                ms += 10
            }
            // How much of it is a sine of 1000 Hz (as close as the fine adjusting leaves it)
            var best = 0.0
            for (f in listOf(998.0, 999.0, 999.5, 1000.0, 1000.5, 1001.0, 1002.0)) {
                val s = heard.indices.sumOf { heard[it] * sin(2 * PI * f * it / outRate) } * 2 / heard.size
                val c = heard.indices.sumOf { heard[it] * kotlin.math.cos(2 * PI * f * it / outRate) } * 2 / heard.size
                best = maxOf(best, s * s + c * c)
            }
            val all = heard.sumOf { it * it } * 2 / heard.size
            println("$rate Hz to $outRate Hz: loudness ${"%.3f".format(kotlin.math.sqrt(all) / 12_000)}, everything else ${"%.1f".format(10 * kotlin.math.log10(maxOf(1e-9, 1 - best / all)))} dB, speed ${b.speed}")
            assertEquals(12_000.0, kotlin.math.sqrt(all), 120.0)
            assertTrue(1 - best / all < 0.001)
            assertEquals(0, b.gaps)
        }
    }

    @Test fun aNewFilmStartsAtOnce() {
        val t = Trip()
        t.run(5.0)
        val out = ShortArray(480)
        repeat(100) { t.buffer.read(out, 240) } // what was left
        t.buffer.push(0, ShortArray(480) { 1000 }) // the sender began anew
        assertNull(t.buffer.waits())
        for (s in 1L..8L) t.buffer.push(s, ShortArray(480) { 1000 })
        repeat(3) { t.buffer.read(out, 240) }
        assertEquals(1000, out[240].toInt())
    }

    /** Whatever comes over the network, in whatever order: it plays something or nothing, and never breaks. */
    @Test fun nothingBreaksIt() {
        val r = Random(4)
        repeat(300) {
            var ms = 0L
            val rate = listOf(8_000, 22_050, 44_100, 48_000, 192_000).random(r)
            val channels = r.nextInt(1, 3)
            val b = LiveBuffer(rate, channels) { ms }
            var seq = 0L
            val out = ShortArray(4_000)
            repeat(1_500) {
                when (r.nextInt(12)) {
                    in 0..5 -> b.push(seq++, ShortArray(r.nextInt(0, 750) * channels) { r.nextInt(-32768, 32768).toShort() })
                    6 -> b.push(r.nextLong(0, 1L shl 32), ShortArray(r.nextInt(1, 3_000)))
                    7 -> seq += r.nextInt(300)
                    8 -> b.wish = listOf(0.0, -50.0, 150.0, 5_000.0, Double.NaN).random(r)
                    9 -> if (r.nextInt(20) == 0) b.playAt(listOf(44_100, 48_000, 96_000).random(r))
                    else -> { b.read(out, r.nextInt(1, 2_000 / channels)); ms += r.nextInt(0, 60) }
                }
            }
            b.waits()
        }
    }

    // ------------------------------------------------------------------------------ Android's mixer

    /**
     * Mixers of all kinds: small quick steps, long ones as with Bluetooth, ones that fill their own buffers first, uneven
     * ones. There must always be enough when they come, and never much more.
     */
    @Test fun writesJustInTime() {
        val rate = 48_000
        for ((stepMs, first, uneven) in listOf(Triple(4.0, 2, 0.5), Triple(20.0, 3, 1.0), Triple(21.33, 1, 2.0), Triple(40.0, 2, 4.0))) {
            val r = Random(5)
            val pace = Pace(rate)
            val step = (stepMs * rate / 1000).toInt()
            val margin = rate * 8 / 1000
            val room = rate * 150 / 1000
            var written = room.toLong()
            var head = 0L
            var t = 0.0
            var mix = 30.0 // the output takes a moment to begin
            var due = 30.0
            var k = 0
            var tooLittle = 0
            var waited = 0.0
            var waits = 0
            val naps = doubleArrayOf(4.0, 5.3, 3.4, 4.7, 2.9)
            val stamps = ArrayDeque<Pair<Double, Long>>()
            while (t < 60_000) {
                val until = t + naps[k++ % naps.size] + r.nextDouble(0.6)
                while (mix <= until) {
                    if (written - head < step) { if (mix > 1_000) tooLittle++ } else head += step
                    while (stamps.isNotEmpty() && stamps.first().second <= head) stamps.removeFirst().let { if (mix > 2_000) { waited += mix - it.first; waits++ } }
                    due += if (head / step < first) 0.3 else stepMs * (1 - 100e-6)
                    mix = due + r.nextDouble(-uneven, uneven) / 2
                }
                t = until
                pace.saw(head, (t * 1e6).toLong() + 1)
                val want = (pace.due((t * 1e6).toLong() + 1) ?: continue) + margin - written
                val n = minOf(want, room - (written - head))
                if (n >= rate / 1000) {
                    written += n
                    stamps.addLast(t to written)
                }
            }
            val wait = waited / waits
            println("steps of $stepMs ms: sound waits ${"%.1f".format(wait)} ms for the mixer, too little $tooLittle times")
            assertEquals("steps of $stepMs", 0, tooLittle)
            assertTrue("$wait", wait < stepMs / 2 + 14)
        }
    }
}
