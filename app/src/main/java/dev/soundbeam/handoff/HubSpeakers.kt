package dev.soundbeam.handoff

import dev.soundbeam.core.SpeakerHere
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.selects.select
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONArray
import org.json.JSONObject

/** What the hub asks this phone's speaker engine. */
interface SpeakersOfThisPhone {
    val here: List<SpeakerHere>
    /** This phone's sound goes to speakers: no reason for the headphones to come here. */
    val soundOnSpeakers: Boolean
    fun peerSetsVolume(ids: Collection<String>, volume: Int)
    /** Another device takes a speaker. Returns when it's free; false if this phone wasn't playing on it. */
    suspend fun peerTakes(ids: Collection<String>, deviceName: String): Boolean
}

// Speakers, between your devices, over Wi-Fi only. Hub.Speakers.cs on Windows describes the messages.

internal fun Hub.speakersJson() = JSONArray().also { a ->
    for (x in speakers?.here.orEmpty()) a.put(JSONObject().put("i", JSONArray(x.ids)).put("n", x.name).put("v", x.volume))
}

internal fun readSpeakers(m: JSONObject): List<SpeakerHere> =
    m.optJSONArray("sp").objects(16).map { SpeakerHere(readIds(it), it.optString("n").take(100), it.optInt("v").coerceIn(0, 100)) }.filter { it.ids.isNotEmpty() }

private fun readIds(m: JSONObject): List<String> {
    val a = m.optJSONArray("i") ?: return emptyList()
    return (0 until minOf(a.length(), 16)).map { a.optString(it) }.filter { it.isNotEmpty() && it.length < 200 }
}

/** The newest value goes out at most every 80 ms while a slider moves, and once more when it stops. */
internal fun Hub.sendVolume(peerId: String, ids: Collection<String>, volume: Int) {
    val key = "$peerId|${ids.firstOrNull() ?: return}"
    synchronized(sentVolumes) { if (sentVolumes.put(key, volume to now) != null) return }
    scope.launch {
        var sent = -1
        fun set(v: Int) = link.send(JSONObject().put("type", "spvol").put("i", JSONArray(ids)).put("v", v), peerId)
        while (true) {
            val v = synchronized(sentVolumes) {
                val (v, at) = sentVolumes.getValue(key)
                if (v == sent && now - at > 300) { sentVolumes.remove(key); null } else v
            } ?: break
            if (v != sent) { sent = v; set(v) }
            delay(80)
        }
        set(sent) // UDP can lose the last one, and that's the one that counts
    }
}

internal suspend fun Hub.askForSpeaker(peerId: String, ids: Collection<String>): Boolean {
    val id = java.util.UUID.randomUUID().toString().replace("-", "").take(16)
    val a = Hub.Answers()
    synchronized(gate) { pending[id] = a }
    try {
        for (i in 0 until 4) {
            if (a.ok.isCompleted || a.done.isCompleted) break
            link.send(JSONObject().put("type", "spwant").put("i", JSONArray(ids)).put("id", id), peerId)
            withTimeoutOrNull(400) { select<Unit> { a.ok.onAwait {}; a.done.onAwait {} } }
        }
        if (a.ok.isCompleted) withTimeoutOrNull(4_000) { a.done.await() }
        return a.done.isCompleted && a.done.await() == "ok"
    } finally {
        synchronized(gate) { pending.remove(id) }
    }
}

internal fun Hub.onSpeakerMessage(type: String, m: JSONObject, p: Peer, via: Via) {
    if (via != Via.WIFI) return
    when (type) {
        "spvol" -> speakers?.peerSetsVolume(readIds(m), m.optInt("v").coerceIn(0, 100))
        "spwant" -> scope.launch { onSpeakerWanted(readIds(m), m.optString("id"), p) }
        "spfreed" -> synchronized(gate) { pending[m.optString("id")] }?.done?.complete(if (m.optBoolean("ok")) "ok" else "no")
    }
}

private suspend fun Hub.onSpeakerWanted(ids: List<String>, id: String, p: Peer) {
    fun answer(what: String) = link.send(
        if (what == "ok") JSONObject().put("type", "ok").put("id", id) else JSONObject().put("type", "spfreed").put("id", id).put("ok", what == "free"), p.id)
    val said = synchronized(handled) {
        if (handled.size > 200) handled.clear()
        handled["sp:$id"].also { if (it == null) handled["sp:$id"] = "ok" }
    }
    // Asked again because the answer got lost: don't take another speaker, just answer again
    answer(said ?: "ok")
    if (said != null) return
    val how = if (speakers?.peerTakes(ids, p.name) == true) "free" else "no"
    synchronized(handled) { handled["sp:$id"] = how }
    answer(how)
    delay(300)
    answer(how) // Wi-Fi may have lost the first
}
