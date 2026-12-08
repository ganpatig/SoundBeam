package dev.soundbeam.core

/**
 * What SoundBeam does when speakers drop out (Wi-Fi lost, phone out of range, speaker restarted),
 * modelled on AirPlay on an iPhone:
 *  - a speaker that stops answering is reconnected quietly, again and again;
 *  - if every speaker is gone, the music pauses instead of carrying on unheard;
 *  - speakers back soon -> the music carries on by itself; back later -> they reconnect and the
 *    music stays paused until you press play; never back -> SoundBeam stops by itself.
 * Pure logic with the clock passed in, so it is unit-tested.
 */
object ReconnectRules {
    /** Waits between reconnect attempts: quick at first, then every 30 s. */
    val RETRY_DELAYS_MS = longArrayOf(1_000, 2_000, 4_000, 8_000, 15_000, 30_000)

    /** Every speaker gone this long -> pause the music. */
    const val PAUSE_AFTER_MS = 1_000L

    /** Speakers back within this time of the pause -> the music carries on by itself. */
    const val RESUME_WITHIN_MS = 30_000L

    /** Speakers gone this long -> stop streaming (Android's screen-cast icon goes away). */
    const val GIVE_UP_MS = 5 * 60_000L

    /** A speaker that played at least this long is reconnected when it drops; sooner means a real error. */
    const val STABLE_MS = 10_000L

    fun retryDelay(attempt: Int): Long = RETRY_DELAYS_MS[attempt.coerceIn(0, RETRY_DELAYS_MS.size - 1)]

    /** A dotted IPv4 address as an Int, or null for anything else (never a DNS lookup). */
    fun ipv4(host: String): Int? {
        val parts = host.split('.')
        if (parts.size != 4) return null
        var v = 0
        for (p in parts) {
            if (p.isEmpty() || p.length > 3 || !p.all { it in '0'..'9' }) return null
            val b = p.toInt()
            if (b > 255) return null
            v = (v shl 8) or b
        }
        return v
    }
}

/** An IPv4 network this phone is on: its own [address] there plus the [prefix] length. */
data class Subnet(val address: Int, val prefix: Int) {
    private val mask: Int get() = if (prefix <= 0) 0 else -1 shl (32 - prefix.coerceAtMost(32))

    /** True if [host] (an IPv4 address) is on this network. Other hosts (names, IPv6) are not. */
    fun contains(host: String): Boolean {
        val h = ReconnectRules.ipv4(host) ?: return false
        return (h and mask) == (address and mask)
    }

    companion object {
        fun of(bytes: ByteArray, prefix: Int): Subnet? {
            if (bytes.size != 4) return null
            var v = 0
            for (b in bytes) v = (v shl 8) or (b.toInt() and 0xFF)
            return Subnet(v, prefix)
        }

        /** "192.168.1.23/24" */
        fun parse(s: String): Subnet? {
            val ip = ReconnectRules.ipv4(s.substringBefore('/')) ?: return null
            val prefix = s.substringAfter('/', "32").toIntOrNull()?.takeIf { it in 0..32 } ?: return null
            return Subnet(ip, prefix)
        }
    }
}

/**
 * What happens to the music while speakers are unreachable. Fed the number of speakers in the
 * session and how many of them are down, every half second and after each change.
 */
class MusicHold(
    private val pauseAfterMs: Long = ReconnectRules.PAUSE_AFTER_MS,
    private val resumeWithinMs: Long = ReconnectRules.RESUME_WITHIN_MS,
    private val giveUpMs: Long = ReconnectRules.GIVE_UP_MS,
) {
    enum class Action {
        NONE,

        /** Every speaker is gone: pause the music, like an iPhone when its AirPlay speaker vanishes. */
        PAUSE,

        /** A speaker came back soon after the pause: let the music carry on. */
        RESUME,

        /** Gone too long to restart the music unannounced: it stays paused, speakers keep reconnecting. */
        KEEP_PAUSED,

        /** A speaker is back after a long drop-out: the user can press play again. */
        BACK,

        /** Gone for good: stop streaming. */
        STOP,
    }

    private var allDownSince = -1L
    private var pausedAt = -1L
    private var kept = false
    private var stopped = false

    /** True while the music is paused by us and will be resumed by us. */
    val holding: Boolean get() = pausedAt >= 0

    fun update(now: Long, speakers: Int, down: Int): Action {
        if (stopped) return Action.NONE
        if (speakers == 0 || down < speakers) {
            allDownSince = -1
            if (pausedAt >= 0) {
                pausedAt = -1
                return Action.RESUME
            }
            if (kept) {
                kept = false
                return if (speakers > 0) Action.BACK else Action.NONE
            }
            return Action.NONE
        }
        if (allDownSince < 0) allDownSince = now
        val gone = now - allDownSince
        if (gone >= giveUpMs) {
            stopped = true
            return Action.STOP
        }
        if (pausedAt < 0 && !kept && gone >= pauseAfterMs) {
            pausedAt = now
            return Action.PAUSE
        }
        if (pausedAt >= 0 && now - pausedAt >= resumeWithinMs) {
            pausedAt = -1
            kept = true
            return Action.KEEP_PAUSED
        }
        return Action.NONE
    }
}
