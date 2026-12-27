package dev.soundbeam.handoff

import android.util.Log
import dev.soundbeam.handoff.Hub.Companion.ANSWER_NEARBY
import dev.soundbeam.handoff.Hub.Companion.ANSWER_WITHIN
import dev.soundbeam.handoff.Hub.Companion.LET_GO_WITHIN
import dev.soundbeam.handoff.Hub.Companion.NEVER
import dev.soundbeam.handoff.Hub.Companion.TAG
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject

// Moving headphones between your devices: Hub.Headphones.cs on Windows has the same rules.

/**
 * Some apps start again by themselves right after the headphones left (ms). Longer would be wrong too: someone who wants them
 * back presses play a second or two later.
 */
private const val STRAY_START = 1_000L

private val Hub.soundOnSpeakers get() = speakers?.soundOnSpeakers == true
private val Hub.busyMoving get() = moving?.left == false

/** Something plays here now, or nothing does. */
fun Hub.setPlaying(on: Boolean) {
    if (on == playing) return
    playing = on
    if (!on) stoppedAt = now
    sayIt()
}

/** A new play here: the headphones come, wherever they are. */
fun Hub.playbackStarted() {
    val t = now
    val fresh = t - stoppedAt > 30_000 && !playing || stoppedAt == NEVER
    startedAt = t
    // While they're being given away the sound moves to the phone's own speaker, which looks like a new start
    if (!s.follow || lettingGo || busyMoving || t < suppressUntil || soundOnSpeakers) return
    val h = following ?: return
    if (h.connected) {
        // Headphones that stay connected to two devices play the one that sends sound: have the other pause
        if (peers.values.any { it.has(h.mac) }) scope.launch { bring(h.mac, auto = true) }
        return
    }
    if (ownerOf(h.mac) != null) {
        Log.i(TAG, "headphones: playing here, taking ${h.name}")
        scope.launch { bring(h.mac, auto = true) }
    } else if (h.mac in s.announcing) listenFor(h.mac)
    // Nobody has them, so they're most likely in their case: one try after a silence, that nobody sees
    else if (fresh) {
        listenFor(h.mac)
        scope.launch { bring(h.mac, auto = true) }
    }
}

/** Headphones that come out of their case say so over Bluetooth: heard while something plays here, they connect here. */
private fun Hub.listenFor(mac: String) {
    val from = startedAt
    link.watchFor(listOf(mac))
    scope.launch { delay(20_000); if (startedAt == from) link.watchFor(emptyList()) }
}

internal fun Hub.onHeadsetHeard(mac: String) {
    link.watchFor(emptyList())
    s.addAnnouncing(mac)
    if (s.follow && playing && moving == null && !soundOnSpeakers && find(mac)?.connected == false && ownerOf(mac) == null) scope.launch { bring(mac, auto = true) }
}

/** A call started or ended here. It takes the headphones, even from a device that plays. */
fun Hub.setCall(on: Boolean) {
    if (on == inCall) return
    inCall = on
    sayIt()
    val h = following ?: return
    if (on && s.follow && (!h.connected || lettingGo)) scope.launch { bring(h.mac, call = true) }
}

private fun Hub.find(mac: String) = local.firstOrNull { it.mac == mac }

private fun Hub.show(m: Hub.Move?) {
    moving = m
    changed()
}

/**
 * Connects headphones (or a Bluetooth speaker) here. The device that has them pauses and lets go first; if none answers,
 * they connect anyway. True once they're connected here.
 * @param auto not asked for by hand: a call on the other device keeps them there
 */
suspend fun Hub.bring(mac: String, auto: Boolean = false, call: Boolean = false): Boolean {
    // A call, or someone who tapped: worth waiting for what's just going on
    if (!auto) for (i in 0 until 50) { if (!busyMoving) break; delay(100) }
    val h = find(mac) ?: return false
    if (call && !inCall) return false
    val owner = ownerOf(mac)
    // Nobody has them and nobody asked: a try that nobody needs to see
    val quiet = auto && (owner == null || h.connected)
    synchronized(gate) {
        if (busyMoving) return false
        moving = Hub.Move(mac, if (owner != null) "Coming from ${owner.name}…" else "Connecting…", quiet)
    }
    changed()
    updateListening()
    val id = Proto.newRequestId()
    val answers = Hub.Answers()
    val ok = answers.ok
    synchronized(gate) { pending[id] = answers }
    var isOff = false // Bluetooth was switched off early, to save the time it takes

    suspend fun ask(to: String?, ms: Long, every: Long, nearby: Boolean) {
        val end = now + ms
        while (now < end && !ok.isCompleted) {
            val want = JSONObject().put("type", "want").put("h", mac).put("id", id).put("auto", auto).put("call", call).put("connected", h.connected)
            if (to != null) link.send(want, to, nearby) else link.tell(want, nearby)
            withTimeoutOrNull(minOf(every, ms)) { ok.await() }
        }
    }

    // Once it has answered: until it has let go. False: it's on a call and keeps them.
    suspend fun letsGo(): Boolean {
        // It lets go over Wi-Fi meanwhile, and Bluetooth is back on the moment it has
        if (!h.connected && !call && owner?.here == true && owner.call.not() && phones.onlyByRestart && !answers.done.isCompleted) isOff = phones.off()
        if (withTimeoutOrNull(LET_GO_WITHIN) { answers.done.await() } != "busy") return true
        notify(News("${owner?.name ?: "Another device"} is on a call", "${h.name} stay there until it ends. Tap to take them now.", null, mac))
        return false
    }

    try {
        var until = 0L // an answer may still come until then, while it already tries to connect
        if (owner != null && !owner.here) ask(owner.id, ANSWER_NEARBY, 1_500, nearby = true)
        else if (owner != null) {
            ask(owner.id, ANSWER_WITHIN, 400, nearby = false)
            if (!ok.isCompleted) {
                // It left the Wi-Fi without a word, or it's off. In the first case Bluetooth still reaches it.
                Log.i(TAG, "headphones: ${owner.name} doesn't answer on Wi-Fi")
                change(owner.id) { it.copy(here = false, speakers = emptyList(), playing = false) }
                updateListening()
                until = now + ANSWER_NEARBY
                scope.launch { ask(owner.id, ANSWER_NEARBY, 1_500, nearby = true) }
            }
        } else if (!peers.isEmpty()) {
            // Someone may have them without us knowing (they connected while the devices couldn't hear each other)
            val nearby = !quiet && peers.values.any { !it.here }
            if (nearby) until = now + ANSWER_NEARBY
            ask(null, 250, 1_000, nearby)
        }
        var asked = ok.isCompleted
        if (asked && !letsGo()) return h.connected
        if (h.connected) return true
        var freed = now
        if (!quiet) show(Hub.Move(mac, "Connecting…", false))
        var done = false
        var i = 0
        while (true) {
            // Restarting Bluetooth also drops a watch or a car for a few seconds, so only when they were let go of for this
            // phone, or someone asked for them by hand
            done = if (isOff) { isOff = false; phones.on(mac) }
                else phones.connect(mac) || (i > 0 || phones.onlyByRestart) && (asked || !auto && !call) && phones.off() && phones.on(mac)
            i++
            if (done) break
            // The other device may need a moment to really let go (a phone switches Bluetooth off for it), and headphones that
            // are free often connect by themselves
            val soon = asked && now - freed < 5_000
            if (soon) {
                delay(400)
                readHeadphones()
                if (find(mac)?.connected == true) { done = true; break }
            }
            if ((soon || i < (if (quiet || phones.onlyByRestart) 1 else 3)) && (asked || !ok.isCompleted)) continue
            // It may have answered meanwhile, or still will: then it's worth trying again
            if (!asked && !ok.isCompleted && now < until) withTimeoutOrNull(until - now) { ok.await() }
            if (asked || !ok.isCompleted) break
            asked = true
            if (!letsGo()) return false
            freed = now
            i = 0
        }
        readHeadphones()
        if (done) {
            for (p in peers.values) if (p.has(mac)) change(p.id) { x -> x.copy(headsets = x.headsets + (mac to false)) }
            if (owner != null || auto) notify(News(h.name, "Now on this phone", true, null))
        } else if (quiet) Log.i(TAG, "headphones: ${h.name} didn't answer (in their case?)")
        else notify(News("Couldn't connect ${h.name}", if (h.worn) "Take them out of their case, then tap to try again." else "Is it switched on? Tap to try again.", false, mac))
        return done
    } finally {
        if (isOff) phones.on(null)
        synchronized(gate) { pending.remove(id) }
        show(null)
        updateListening()
    }
}

/** Disconnects them here. What played pauses first, so it doesn't carry on out loud. */
suspend fun Hub.letGo(mac: String): Boolean {
    lettingGo = true
    try {
        phones.pauseMusic()
        val ok = phones.disconnect(mac)
        readHeadphones()
        return ok
    } finally {
        suppressUntil = now + STRAY_START
        lettingGo = false
    }
}

internal suspend fun Hub.onWant(m: JSONObject, p: Peer, via: Via) {
    val mac = m.optString("h").uppercase()
    val id = m.optString("id")
    fun answer(what: String) {
        synchronized(handled) { handled[id] = what }
        link.send(JSONObject().put("type", what).put("h", mac).put("id", id), p.id, nearby = via == Via.BLUETOOTH)
    }
    val said = synchronized(handled) {
        if (handled.size > 200) handled.clear()
        handled[id].also { if (it == null) handled[id] = "" }
    }
    if (said != null) {
        if (said.isNotEmpty()) answer(said) // asked again: the answer got lost
        return
    }
    val h = find(mac)
    if (h?.connected != true) {
        if (m.has("to")) answer("released") // it thinks they're here
        return
    }
    val byHand = !m.optBoolean("auto") && !m.optBoolean("call")
    if (inCall && !byHand) return answer("busy")
    answer("ok")
    if (m.optBoolean("connected")) {
        // They have them too: this phone only has to be silent
        suppressUntil = now + STRAY_START
        phones.pauseMusic()
        suppressUntil = now + STRAY_START
        answer("released")
        Log.i(TAG, "headphones: paused for ${p.name}")
        return
    }
    Log.i(TAG, "headphones: ${h.name} go to ${p.name}")
    var mine = Hub.Move(mac, "Going to ${p.name}…", false)
    show(mine)
    var off = false
    try {
        var let = !phones.onlyByRestart && letGo(mac)
        if (!let) {
            // Android only lets go when Bluetooth goes off: said first, while it can still be heard
            lettingGo = true
            phones.pauseMusic()
            answer("released")
            delay(if (via == Via.BLUETOOTH) 1_500 else 100)
            off = phones.off()
            let = off
            lettingGo = false
            suppressUntil = now + STRAY_START
            if (!let) notify(News("Disconnect ${h.name} to switch them", "${p.name} wants them, and Android doesn't let SoundBeam disconnect them.", false, null))
        } else answer("released")
        mine = mine.copy(left = true)
        show(mine)
        // Over Bluetooth alone it can't be heard that they arrived: the time a connection takes
        val most = if (off && via == Via.BLUETOOTH) 8_000L else LET_GO_WITHIN
        val end = now + most
        while (let && now < end && moving === mine && peers[p.id]?.has(mac) != true) delay(200)
        if (off) { delay(1_000); off = false; phones.on(null) }
        if (peers[p.id]?.has(mac) == true) notify(News(h.name, "Now on ${p.name}. Tap to take them back.", true, mac))
    } finally {
        lettingGo = false
        if (off) phones.on(null)
        if (moving === mine) show(null)
    }
}
