package dev.soundbeam.handoff

import kotlin.math.abs

/**
 * Tells a device whose clock is wrong from a message that's only old. One may have waited while this device or the network
 * slept, or have been recorded by someone. A wrong clock is always wrong by the same; whatever is old gets older.
 */
internal class Clocks {
    private class Strange(val off: Long, val at: Double, var sure: Boolean = false)
    private val strange = HashMap<String, Strange>()

    /**
     * This device's message is [old] by its clock (ms). True: it counts.
     * @param now seconds, by a clock that nobody sets
     */
    fun counts(device: String, old: Long, now: Double): Boolean {
        if (abs(old) <= FRESH) {
            strange.remove(device)
            return true
        }
        val before = strange[device]
        if (before == null || abs(before.off - old) > 3_000) strange[device] = Strange(old, now)
        else if (now - before.at > 5) before.sure = true
        return false
    }

    /** By so much a device's clock is wrong (ms), or null. */
    val off: Long? get() = strange.values.firstOrNull { it.sure }?.off

    private companion object {
        /** Older messages don't count, so a recorded one is worth nothing later. */
        const val FRESH = 120_000L
    }
}
