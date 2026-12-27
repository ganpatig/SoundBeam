package dev.soundbeam.core

import kotlin.math.abs

/**
 * The volume of one speaker, shared by everyone who can change it: this phone (keys, sliders), the speaker's own buttons,
 * its own app, and your other devices. The same as VolumeLink.cs on Windows.
 *
 * Speakers answer every change by saying their new volume, some at once, some a moment later, and while a key is held
 * those answers are always a few steps behind. Taken for somebody's wish they pull the volume back, and keys seem to do
 * nothing. So what the speaker says only counts when it can't be an answer: not while a change is on its way, and not
 * when it is one of the values just sent. They answer in order, so once the newest of those has its answer, that's over.
 *
 * @param now seconds, never going back
 */
class VolumeLink(private val now: () -> Double, start: Int = 50) {
    private class Said(val value: Int, var at: Double) {
        /** For one sent there: the speaker has said it back. */
        var answered = false
    }

    private val sent = ArrayList<Said>()
    /** What the speaker said back lately. */
    private val answers = ArrayList<Said>()
    /** It says volumes back as they were sent, to the number. Some have a scale of their own. */
    private var exact = true
    private var shown = start.coerceIn(0, 100)
    private var next: Int? = null
    private var late: Int? = null
    private var count = 0
    private var busy = false
    private var ours = false

    /** The volume to show: the newest anyone chose. */
    val value: Int @Synchronized get() = shown

    /** Goes up with every change made here, and once more when the speaker has it. For [hear]. */
    val changes: Int @Synchronized get() = count

    /** The volume used last time, for a speaker that can't say its own. */
    @Synchronized fun remember(v: Int) { shown = v.coerceIn(0, 100) }

    /** Somebody picks a volume here. True: start sending ([take] until it's null); else someone already does. */
    @Synchronized fun choose(v: Int): Boolean {
        shown = v.coerceIn(0, 100)
        next = shown
        late = null
        ours = true
        count++
        if (busy) return false
        busy = true
        return true
    }

    /** The value to send now; null when the speaker has the newest. Of many in between only the newest goes out. */
    @Synchronized fun take(): Int? {
        // The one before has only just arrived: its answer comes from now on
        sent.lastOrNull()?.at = now()
        val v = next
        if (v == null) {
            busy = false
            count++
            return null
        }
        next = null
        note(v)
        return v
    }

    /** A volume that went out some other way (AirPlay wants one before the sound starts). */
    @Synchronized fun sent(v: Int) {
        count++
        note(v)
    }

    private fun note(v: Int) {
        forget()
        // The same once more, as with a key held at the top: one answer does for both
        val last = sent.lastOrNull()
        if (last?.value == v) last.at = now() else sent.add(Said(v, now()))
    }

    private fun forget() { now().let { t -> sent.removeAll { t - it.at > ECHO_FOR } } }

    /**
     * The speaker says its volume. True if that's somebody else's change: [value] has it now, and it isn't sent back.
     * @param asked when it was asked for its volume: [changes] at that moment. An answer to a question from before a
     *   change says nothing about now, however late it comes.
     */
    @Synchronized fun hear(said: Int, asked: Int? = null): Boolean {
        val v = said.coerceIn(0, 100)
        if (asked != null && (asked != count || busy)) return false
        late = null
        if (isAnswer(v)) return false
        if (busy || recent()) {
            late = v
            return false
        }
        return accept(v)
    }

    /** For a moment after the last change: what the speaker said meanwhile, if it turns out to be someone else's change. */
    @Synchronized fun hearLate(): Boolean {
        val v = late ?: return false
        if (busy || recent()) return false
        late = null
        return !isAnswer(v) && accept(v)
    }

    /** Playing starts there: the speaker's own volume counts. */
    @Synchronized fun takeOver(v: Int) {
        shown = v.coerceIn(0, 100)
        ours = false
    }

    private fun recent() = sent.isNotEmpty() && now() - sent.last().at < SETTLE

    /** One of the values just sent, said back? Not any more once the newest was, and nothing came for a moment after that. */
    private fun isAnswer(v: Int): Boolean {
        forget()
        val t = now()
        if (sent.none { abs(it.value - v) <= SAME }) return false
        if (sent.all { it.answered } && t - answers.last().at > TWICE) return false
        answers.removeAll { t - it.at > TWICE }
        if (sent.none { it.value == v }) exact = false
        val alike = sent.filter { if (exact) it.value == v else abs(it.value - v) <= SAME }
        val next = sent.firstOrNull { !it.answered }
        // The newest, and none before was like it: that's the last answer. Some speakers leave out those before.
        if (alike.singleOrNull() === sent.last()) sent.forEach { it.answered = true }
        // Else in the order they were sent. The same as a moment ago may be the same answer once more.
        else if (next != null && next in alike && answers.none { it.value == v }) next.answered = true
        answers.add(Said(v, t))
        return true
    }

    private fun accept(v: Int): Boolean {
        forget()
        if (abs(v - shown) <= (if (sent.isNotEmpty()) SAME else if (ours) 1 else 0)) return false
        shown = v
        ours = false
        return true
    }

    companion object {
        /** Scales differ a little (AirPlay's decibels, Chromecast's 0 to 1): this close is the same volume. */
        const val SAME = 2
        /** How long a speaker may still be answering a change (seconds). */
        const val ECHO_FOR = 3.0
        /** Some say it twice, or two answers overtake each other: within this time (seconds). */
        const val TWICE = 0.6
        /** What it said during a change is looked at again this long after the last one (seconds). */
        const val SETTLE = 0.7
    }
}

/**
 * Moves several speakers together and keeps their balance. A speaker that hits 0 or 100 on the way gets its distance to
 * the others back when the volume returns: turning everything down and up again leaves each speaker as it was.
 */
class VolumeGroup {
    private var base: Map<String, Int> = emptyMap()
    private var last: Map<String, Int> = emptyMap()
    private var moved = 0
    private var at = Double.NEGATIVE_INFINITY

    /** The new volumes for [now], all moved by [by]. */
    fun move(now: Map<String, Int>, by: Int, time: Double): Map<String, Int> {
        if (now.isEmpty()) return emptyMap()
        // After a while without a change, or when someone moved one speaker, the balance is taken anew
        if (time - at > 5 || now != last) {
            base = now.toMap()
            moved = 0
        }
        at = time
        // Never further than where the last speaker stops moving, so the way back starts at once
        moved = (moved + by).coerceIn(-base.values.max(), 100 - base.values.min())
        last = base.mapValues { (it.value + moved).coerceIn(0, 100) }
        return last
    }
}
