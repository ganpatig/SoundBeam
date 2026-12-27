package dev.soundbeam.live

import kotlin.math.PI
import kotlin.math.abs
import kotlin.math.cos
import kotlin.math.floor
import kotlin.math.max
import kotlin.math.min
import kotlin.math.roundToInt
import kotlin.math.sin

/**
 * The listening phone's reserve: sound that has arrived and isn't played yet. As little as the network allows, since every
 * millisecond in here is one the lips are ahead.
 *
 * - How much that is it sees for itself: how far the reserve dipped at worst within the last two minutes, and [KEEP] more.
 *   What's too much or too little goes by playing at most half a percent faster or slower, which nobody hears. That also
 *   makes up for the two devices' clocks, which never run quite alike.
 * - Sound that comes too late isn't played late. After a gap it goes on where the film is by then.
 * - [wish] is waiting that's wanted: the picture may be waiting for the headphones of the device that shows it.
 *
 * Reads at the output's own rate, so Android can play it the quick way. All positions count frames of the sender's sound.
 */
class LiveBuffer(val rate: Int, val channels: Int, private val now: () -> Long = { System.nanoTime() / 1_000_000 }) {
    private enum class State { WAITING, PLAYING, GAP }

    private val size = Integer.highestOneBit(rate * 4) // 2 to 4 s
    private val ring = ShortArray(size * channels)
    private var state = State.WAITING
    private var written = 0L
    private var at = 0.0
    private var expected = -1L
    /** Where the last sound that's more than silence ends: a gap after silence isn't one. */
    private var loudTo = 0L
    /** What a filled hole would go on with, so nothing clicks where the real sound follows. */
    private val tail = ShortArray(JOIN * channels)
    private var tailLeft = 0

    private var step = 1.0
    private var taps = Taps(1.0)

    /** How long sound should wait in here to be in step with the picture (ms). Counts only when it's more than the network needs. */
    @Volatile var wish = 0.0
    var speed = 1.0
        private set
    /** Gaps that could be heard. */
    var gaps = 0
        private set

    private var gain = 0f
    private var from = 0.0
    private var blend = 0
    private var dryAt = 0.0
    private var dryQuiet = false
    private var drySince = 0L

    // How full it is right after sound has come (added up over half a second), and at the lowest point
    private var highs = 0.0
    private var pushes = 0
    private var low = Double.NaN
    private var partSince = 0L
    private var usual = Double.NaN
    /** How far it dipped below the usual at worst, for each five seconds of the last two minutes. */
    private val dips = DoubleArray(24)
    private var dip = 0
    private var dipSince = 0L
    private var begunAt = NEVER
    private var deepAt = NEVER
    private var farOff = 0

    private fun ms(frames: Double) = frames * 1000 / rate
    private fun frames(ms: Double) = ms * rate / 1000

    /** How long sound that has just arrived waits in here (ms), or null while nothing plays. */
    @Synchronized fun waits(): Double? = usual.takeUnless { it.isNaN() || state == State.WAITING }

    /** What the network needs, or what the picture allows if that's more. */
    private fun target(t: Long): Double {
        val first = if (begunAt == NEVER || t - begunAt < FIRST_FOR) FIRST else 0.0
        return max(min(max(max(dips.max(), first), thisDip(t)), DEEPEST) + KEEP, min(wish, WISH_MOST))
    }

    /** How deep the gap is that it's in. One deep one in two minutes is let go: more delay for all of the film would be worse. */
    private fun thisDip(t: Long): Double {
        if (state != State.GAP || dryQuiet || usual.isNaN()) return 0.0
        val d = usual - low
        return if (d > DEEP && (deepAt == NEVER || t - deepAt > DEEP_FOR)) 0.0 else d
    }

    /** The output runs at [outRate], or is a new one: what comes next begins afresh, right on time. */
    @Synchronized fun playAt(outRate: Int) {
        step = rate.toDouble() / outRate
        taps = Taps(min(1.0, outRate.toDouble() / rate))
        state = State.WAITING
    }

    // ------------------------------------------------------------------------------ what arrives

    @Synchronized fun push(seq: Long, pcm: ShortArray) {
        val n = pcm.size / channels
        if (n == 0) return
        if (expected >= 0) {
            val missing = seq - expected
            if (missing in -64L..-1L) return // twice, or too late
            if (missing in 1L..rate / n) patch((missing * n).toInt()) else if (missing != 0L) clear() // it began anew
        }
        expected = seq + 1
        write(pcm, n)
        if (state == State.PLAYING) {
            highs += ms(written - at)
            pushes++
        }
    }

    private fun write(pcm: ShortArray, n: Int) {
        var loud = false
        for (i in 0 until n) {
            val to = ((written + i) and (size - 1L)).toInt() * channels
            for (c in 0 until channels) {
                var v = pcm[i * channels + c].toInt()
                if (abs(v) > QUIET) loud = true
                if (tailLeft > 0) v += (tail[(JOIN - tailLeft) * channels + c] - v) * tailLeft / JOIN
                ring[to + c] = v.toShort()
            }
            if (tailLeft > 0) tailLeft--
        }
        written += n
        if (loud) loudTo = written
        // Nobody reads (the output is changing): the oldest goes
        if (written - at > size - 2 * REACH) at = (written - size + 2 * REACH).toDouble()
    }

    /** Lost on the way: the sound before it, back and forth and fading, so a short hole isn't heard and a long one doesn't hum. */
    private fun patch(n: Int) {
        val end = written
        val span = min(end, rate / 200L).toInt()
        val fade = rate / 50
        fun fill(i: Int, c: Int): Short {
            if (span == 0 || i >= fade) return 0
            val k = (i % (2 * span)).let { if (it < span) it else 2 * span - 1 - it }
            return (ring[((end - 1 - k) and (size - 1L)).toInt() * channels + c] * (fade - i) / fade).toShort()
        }
        for (i in 0 until JOIN) for (c in 0 until channels) tail[i * channels + c] = fill(n + i, c)
        for (i in 0 until n) {
            val to = ((end + i) and (size - 1L)).toInt() * channels
            for (c in 0 until channels) ring[to + c] = fill(i, c)
        }
        written += n
        tailLeft = JOIN
    }

    @Synchronized fun clear() {
        written = 0
        at = 0.0
        loudTo = 0
        expected = -1
        tailLeft = 0
        state = State.WAITING
    }

    // ------------------------------------------------------------------------------ what's played

    /** What's there to play without touching the end (ms). */
    private fun left() = ms(written - REACH - FADE * step - at)

    /** Fills [out] with the next [n] frames at the output's rate: sound, or silence while there's none. */
    @Synchronized fun read(out: ShortArray, n: Int) {
        val t = now()
        if (state == State.GAP) {
            // The film goes on meanwhile, and so does this, silently
            at += step * n
            if (!dryQuiet) low = min(low, left())
            if (ms(written - dryAt) >= target(t)) resume(t)
            else if (t - drySince > LOST) clear()
        } else if (state == State.WAITING && written > 0 && ms(written - at) >= target(t)) begin(t)
        if (state != State.PLAYING) return out.fill(0, 0, n * channels)

        val go = step * speed
        if (left() >= ms(go * n)) {
            play(out, n, go, end = false)
            low = left().let { if (low.isNaN()) it else min(low, it) }
            if (t - partSince >= PART) steer(t)
            return
        }
        // It ends here: softly
        val k = min(n, floor(max(0.0, written - REACH - at) / go).toInt())
        play(out, k, go, end = true)
        out.fill(0, k * channels, n * channels)
        dryAt = at
        dryQuiet = dryAt - loudTo > rate / 50
        drySince = t
        at += go * (n - k)
        if (!dryQuiet) {
            gaps++
            low = min(if (low.isNaN()) 0.0 else low, left())
        }
        state = State.GAP
    }

    private fun begin(t: Long) {
        val wait = target(t)
        if (begunAt == NEVER) {
            begunAt = t
            dipSince = t
        }
        start(max(at, written - frames(wait)), t)
    }

    /** Sound again: as much later than before as it takes for the next hiccup of this kind to fit in. */
    private fun resume(t: Long) {
        val wait = target(t)
        if (!dryQuiet && !usual.isNaN()) {
            dips[dip] = max(dips[dip], thisDip(t))
            if (usual - low > DEEP) deepAt = t
        }
        start(max(dryAt, written - frames(wait)), t)
    }

    private fun start(where: Double, t: Long) {
        at = where
        state = State.PLAYING
        usual = ms(written - at)
        gain = 0f
        blend = 0
        speed = 1.0
        farOff = 0
        partSince = t
        highs = 0.0
        pushes = 0
        low = Double.NaN
    }

    /** Twice a second: a trace faster if more waits here than it takes, slower if it's getting tight. */
    private fun steer(t: Long) {
        partSince = t
        if (pushes == 0) return
        usual = highs / pushes
        dips[dip] = max(dips[dip], usual - low)
        if (t - dipSince >= DIP_FOR) {
            dipSince = t
            dip = (dip + 1) % dips.size
            dips[dip] = 0.0
        }
        highs = 0.0
        pushes = 0
        low = Double.NaN
        val over = usual - target(t)
        farOff = if (abs(over) > JUMP) farOff + 1 else 0
        if (farOff > 1) {
            // Too far for gliding: in one go, softly
            val to = at + frames(over)
            if (to > max(0.0, written - size + 2.0 * REACH)) {
                from = at
                at = to
                blend = JOIN
                usual -= over
            }
            farOff = 0
            speed = 1.0
            return
        }
        val want = if (abs(over) < 2.5) 0.0 else (over * PER_MS).coerceIn(-FASTEST, FASTEST)
        speed += (want - (speed - 1)).coerceIn(-0.002, 0.002)
    }

    private fun play(out: ShortArray, n: Int, go: Double, end: Boolean) {
        for (i in 0 until n) {
            // In: from silence to full within FADE frames; out: the last ones the other way round
            if (gain < 1f) gain = min(1f, gain + 1f / FADE)
            val g = if (end) min(gain, (n - 1 - i).toFloat() / FADE) else gain
            val whole = floor(at).toLong()
            taps.set(at - whole)
            for (c in 0 until channels) out[i * channels + c] = short(sample(whole, c) * g)
            if (blend > 0) {
                val old = floor(from).toLong()
                taps.set(from - old)
                for (c in 0 until channels) {
                    val v = out[i * channels + c]
                    out[i * channels + c] = short(v + (sample(old, c) * g - v) * blend / JOIN)
                }
                from += go
                blend--
            }
            at += go
        }
    }

    private fun short(v: Float) = v.roundToInt().coerceIn(-32768, 32767).toShort()

    private fun sample(whole: Long, c: Int): Float {
        var v = 0f
        for (k in 0 until Taps.N) {
            val p = whole + k - (Taps.N / 2 - 1)
            if (p >= 0) v += taps.now[k] * ring[(p and (size - 1L)).toInt() * channels + c]
        }
        return v
    }

    /** What lies between two samples: a windowed sinc, worked out once for 256 places in between. */
    private class Taps(cut: Double) {
        private val table = Array(PLACES + 1) { place ->
            val x0 = place.toDouble() / PLACES
            val row = DoubleArray(N) { k ->
                val x = k - (N / 2 - 1) - x0
                val window = cos(PI * x / N).let { it * it } // zero at both ends
                val s = PI * x * cut
                (if (abs(s) < 1e-9) 1.0 else sin(s) / s) * cut * window
            }
            val sum = row.sum()
            FloatArray(N) { (row[it] / sum).toFloat() }
        }
        val now = FloatArray(N)

        fun set(part: Double) {
            val x = part * PLACES
            val i = x.toInt().coerceIn(0, PLACES - 1)
            val f = (x - i).toFloat()
            val a = table[i]
            val b = table[i + 1]
            for (k in 0 until N) now[k] = a[k] + (b[k] - a[k]) * f
        }

        companion object {
            const val N = 16
            const val PLACES = 256
        }
    }

    companion object {
        /** Left at the worst moment (ms). */
        const val KEEP = 5.0
        /** How far it's expected to dip until that's been seen (ms), and for how long that counts. */
        const val FIRST = 25.0
        private const val FIRST_FOR = 10_000L
        /** A dip like this (ms) once in two minutes is a gap to live with; from the second on they're made up for, up to DEEPEST. */
        const val DEEP = 70.0
        private const val DEEP_FOR = 120_000L
        const val DEEPEST = 160.0
        private const val WISH_MOST = 1000.0
        private const val PART = 500L
        private const val DIP_FOR = 5_000L
        /** After this long without a sound (ms) it begins anew. */
        private const val LOST = 600L
        private const val JUMP = 60.0
        private const val FASTEST = 0.005
        private const val PER_MS = 0.0004
        /** Samples up to this are silence. */
        private const val QUIET = 4
        /** Frames from silence to full. */
        private const val FADE = 64
        /** Frames in which one sound turns into another. */
        private const val JOIN = 128
        /** Frames needed ahead of the one that's played. */
        private const val REACH = 9
        private const val NEVER = Long.MIN_VALUE
    }
}
