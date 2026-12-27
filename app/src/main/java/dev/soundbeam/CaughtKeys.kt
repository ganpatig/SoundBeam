package dev.soundbeam

import kotlin.math.sign

/**
 * Tells how often a volume key was pressed, from what Android reports about the phone's own volume, which is put back to
 * [held] after every press. Each report is about one press, or about putting it back. How far it moved says nothing: a press
 * that Android was still carrying out while the volume was put back makes it jump by two or three.
 *
 * No press may ever count twice: a volume that runs ahead of the finger is worse than one that's a step behind. And it stops
 * when the finger does: a held key repeats every 50 ms, which can be faster than a busy phone puts the volume back. So all
 * the reports that wait are counted first, and answered together.
 */
internal class CaughtKeys {
    /** A little above zero, so a press either way changes it. */
    var held = 1
        private set
    /** Where the latest report left it, and from where. Below 0: not known. */
    private var latest = -1
    private var before = -1
    private var at = 0L
    private var steps = 0

    /** The volume is about to be put there from wherever it was, and stays there from now on. */
    fun hold(at: Int) { held = at; latest = -1; steps = 0 }

    /**
     * Android reported a change of the phone's own volume.
     * @param now in ms
     * @return true: [answer] it, once the other reports that wait were handed over too
     */
    fun report(from: Int, to: Int, now: Long): Boolean {
        // The same again, faster than any key repeats: the same press, reported twice
        val twice = from == before && to == latest && now - at < 20
        before = from
        at = now
        if (twice) return to != held || steps != 0
        if (to != held) steps += (to - from).sign
        // It has moved since the latest report: a very busy phone leaves some out. At least one of those was a press
        if (latest >= 0 && from != latest) steps += (from - held).sign
        latest = to
        return to != held || steps != 0
    }

    /** Puts the volume back if it's away. @return how many steps up (or down, below 0) were pressed since the last time */
    fun answer(putBack: () -> Unit): Int {
        if (latest != held) putBack()
        return steps.also { steps = 0 }
    }
}
