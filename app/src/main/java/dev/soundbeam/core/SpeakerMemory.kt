package dev.soundbeam.core

import android.content.SharedPreferences
import org.json.JSONArray
import org.json.JSONObject
import java.net.InetSocketAddress
import java.net.Socket
import java.net.URI

/** One way to reach a speaker, as it was last seen: kept between starts, so the list is there at once. */
class KnownWay(var device: Device, /** The speaker's id in SoundBeam: it stays when the router gives it another address. */ var speaker: String, var seen: Long)

/**
 * The speakers this phone knows. A search never empties the list: what it finds is added as it comes, a speaker that was
 * there and isn't found is asked directly, and only one that stays silent twice goes. The same as SpeakerMemory.cs on Windows.
 * Not thread-safe: the engine calls it under its own lock.
 */
class SpeakerMemory(saved: List<KnownWay> = emptyList(), /** A speaker got its id: settings kept under its old ones move there. */ private val named: (Device, String) -> Unit = { _, _ -> }) {
    private class Entry(val way: KnownWay) { var here = false; var missed = 0; /** The search that heard it last. */ var heard = 0 }

    private val all = LinkedHashMap<String, Entry>()
    private var search = 1
    private var cache: List<SpeakerGroup>? = null

    init {
        val old = System.currentTimeMillis() - 90L * 24 * 3600_000 // not seen for this long: forgotten
        for (w in saved) if (w.device.host.isNotEmpty() && w.speaker.isNotEmpty() && w.seen > old) all.putIfAbsent(w.device.id, Entry(w))
    }

    /** The speakers in this network right now, by name. */
    val here: List<SpeakerGroup> get() = cache ?: Speakers.group(all.values.filter { it.here }.map { it.way.device }, ::hostSpeaker).also { cache = it }

    fun toSave() = all.values.map { it.way }.sortedByDescending { it.seen }.take(200)

    /**
     * These answered. True if the list looks different now.
     * @param asked not heard in the search: something answered at the address it had. By now that can be another speaker.
     */
    fun found(devices: List<Device>, asked: Boolean = false): Boolean {
        var changed = false
        for (d in devices) {
            // Another speaker has this address now (another home, or the router moved them around)
            for ((id, e) in all) if (id != d.id && e.here && same(e.way.device, d)) { e.here = false; changed = true }
            val known = all.getOrPut(d.id) { Entry(KnownWay(d, newSpeaker(d).also { named(d, it) }, 0)) }
            // One speaker is never at two addresses
            val elsewhere = all.values.filter { it !== known && it.here && it.way.speaker == known.way.speaker && Speakers.groupKey(it.way.device) != Speakers.groupKey(d) }
            if (elsewhere.isNotEmpty()) {
                val both = elsewhere.any { it.heard == search }
                if (both && asked) continue
                changed = true
                if (!both) elsewhere.forEach { it.here = false } // it moved: its other ways will be heard there in a moment
                else {
                    // Two speakers that had the same address once, one after the other
                    known.here = false
                    known.way.speaker = newSpeaker(d)
                }
            }
            if (!asked) known.heard = search
            val now = complete(d, known.way.device)
            changed = changed || !known.here || now != known.way.device
            known.way.device = now
            known.way.seen = System.currentTimeMillis()
            known.here = true
            known.missed = 0
        }
        if (changed) cache = null
        return changed
    }

    /** Ways that aren't confirmed: from earlier days ([onList] false), or on the list but not in this search. */
    fun unconfirmed(onList: Boolean, found: Set<String>) = all.values.filter { it.here == onList && it.way.device.id !in found }.map { it.way.device }

    /** A search ended. What neither it nor a direct question reached twice in a row isn't here any more. */
    fun searched(found: Set<String>, keep: (String) -> Boolean): Boolean {
        var changed = false
        for (e in all.values) if (e.here && e.way.device.id !in found && !keep(e.way.speaker) && ++e.missed >= 2) { e.here = false; changed = true }
        if (changed) cache = null
        search++
        return changed
    }

    /** A search can hear one half of what an AirPlay speaker says: the other half is kept from before. */
    private fun complete(now: Device, before: Device): Device {
        val airplay = now.protocol == Protocol.AIRPLAY || now.protocol == Protocol.AIRPLAY2
        if (now.host != before.host || !airplay) return now
        if (now.protocol == Protocol.AIRPLAY && before.protocol == Protocol.AIRPLAY2) return before.copy(txt = before.txt + ("raopport" to now.port.toString()))
        val port = before.txt["raopport"]
        return if ("raopport" !in now.txt && port != null) now.copy(txt = now.txt + ("raopport" to port)) else now
    }

    private fun same(a: Device, b: Device) = a.host == b.host && a.port == b.port && kind(a.protocol) == kind(b.protocol) && a.renderer == null && b.renderer == null
    private fun kind(p: Protocol) = if (p == Protocol.AIRPLAY2) Protocol.AIRPLAY else p

    private fun newSpeaker(d: Device): String {
        val host = Speakers.groupKey(d)
        hostSpeaker(host)?.let { return it } // the same box as another way that's here
        var id = "net:$host"
        var n = 2
        while (all.values.any { it.way.speaker == id && Speakers.groupKey(it.way.device) != host }) id = "net:$host#${n++}"
        return id
    }

    /** The id of the speaker at an address: the one most of its ways already have. */
    private fun hostSpeaker(host: String): String? = all.values.filter { it.here && Speakers.groupKey(it.way.device) == host }
        .groupBy { it.way.speaker }.entries.sortedWith(compareByDescending<Map.Entry<String, List<Entry>>> { it.value.size }.thenBy { it.key }).firstOrNull()?.key

    companion object {
        /** A quick knock on the speaker's own port. False too for the ways that have none (SoundBeam Live). */
        fun answers(d: Device, patienceMs: Int): Boolean {
            val r = d.renderer
            val port = when {
                d.protocol == Protocol.LIVE || d.txt["live"] == "1" -> 0
                r != null -> runCatching { URI(r.avTransportUrl).port }.getOrDefault(0)
                else -> d.port
            }
            return port > 0 && runCatching { Socket().use { it.connect(InetSocketAddress(d.host, port), patienceMs) } }.isSuccess
        }
    }
}

/** What's kept about speakers: volumes, delays, how each one is connected, and which ones there are. */
class SpeakerStore(private val prefs: SharedPreferences) {
    private fun json(key: String) = runCatching { JSONObject(prefs.getString(key, "{}")!!) }.getOrDefault(JSONObject())
    private fun <T> map(key: String, read: (JSONObject, String) -> T) = java.util.concurrent.ConcurrentHashMap<String, T & Any>().also { m -> json(key).let { j -> j.keys().forEach { k -> read(j, k)?.let { m[k] = it } } } }

    val volumes: MutableMap<String, Int> = map("volumes") { j, k -> j.optInt(k) }
    val delays: MutableMap<String, Int> = map("delays") { j, k -> j.optInt(k) }
    val used: MutableMap<String, Long> = map("used") { j, k -> j.optLong(k) }
    /** The connection picked per speaker. Before 1.0 the key was the address alone. */
    val via: MutableMap<String, String> = map("via") { j, k -> j.optString(k) }.also { m -> for ((k, v) in m.toMap()) if (!k.startsWith("net:")) { m.remove(k); m["net:$k"] = v } }
    /** AirPlay 2 speakers that only played over AirPlay 1: they're asked that way at once. */
    val airPlay1: MutableSet<String> = java.util.concurrent.ConcurrentHashMap.newKeySet<String>().also { it.addAll(prefs.getStringSet("airplay1", emptySet())!!) }

    var known: List<KnownWay> = runCatching {
        val a = JSONArray(prefs.getString("speakers", "[]"))
        (0 until a.length()).map { a.getJSONObject(it) }.map { o -> KnownWay(DeviceJson.read(o), o.getString("speaker"), o.getLong("seen")) }
    }.getOrDefault(emptyList())

    /** Before 1.0 delays were kept for each connection of a speaker, not for the speaker. */
    fun moved(d: Device, speaker: String) { delays.remove(d.id)?.let { if (it > 0) delays[speaker] = it } }

    private val handler = java.util.concurrent.Executors.newSingleThreadScheduledExecutor { Thread(it, "speaker-settings").apply { isDaemon = true } }
    private var soon: java.util.concurrent.ScheduledFuture<*>? = null

    /** Kept a moment after the last change: a volume slider moves in many small steps. */
    @Synchronized fun save() {
        soon?.cancel(false)
        soon = handler.schedule({ saveNow() }, 800, java.util.concurrent.TimeUnit.MILLISECONDS)
    }

    fun saveNow() {
        val e = prefs.edit()
        for ((key, m) in mapOf("volumes" to volumes, "delays" to delays, "used" to used, "via" to via)) e.putString(key, JSONObject(m.toMap()).toString())
        e.putStringSet("airplay1", airPlay1.toSet())
        e.putString("speakers", JSONArray(known.map { w -> DeviceJson.write(w.device).put("speaker", w.speaker).put("seen", w.seen) }).toString())
        e.apply()
    }
}
