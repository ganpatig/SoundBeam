package dev.soundbeam.handoff

import android.os.SystemClock
import android.util.Log
import dev.soundbeam.core.PeerSpeaker
import dev.soundbeam.core.SpeakerHere
import dev.soundbeam.core.SpeakerPeers
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import org.json.JSONArray
import org.json.JSONObject
import java.util.concurrent.ConcurrentHashMap

/** One of your devices, as it last described itself. A finished picture: a new message makes a new one. */
data class Peer(
    val id: String,
    val name: String = "",
    val plat: String = "",
    /** The headphones paired there (address), and whether they're connected there. */
    val headsets: Map<String, Boolean> = emptyMap(),
    /** The network speakers it plays on. */
    val speakers: List<SpeakerHere> = emptyList(),
    val playing: Boolean = false,
    val call: Boolean = false,
    /** It answered over Wi-Fi when it was last asked. */
    val here: Boolean = false,
    val heard: Long = Long.MIN_VALUE,
) {
    fun has(mac: String) = headsets[mac] == true
    val isPhone get() = plat == "android"
}

/**
 * A sentence for the user about what just happened.
 * @param ok true: it worked. false: it didn't. null: just so you know.
 * @param take a tap brings these headphones here
 */
data class News(val title: String, val text: String, val ok: Boolean?, val take: String?)

/** What the hub needs from Android (the tests hand in pretend headphones). Every call may take a while. */
interface Headphones {
    fun list(): List<Headset>
    /** The gentle way. False when they don't answer, or Android doesn't let this app do it. */
    suspend fun connect(mac: String): Boolean
    suspend fun disconnect(mac: String): Boolean
    /** Android lets this app connect and disconnect headphones only by switching Bluetooth off and on. */
    val onlyByRestart: Boolean
    /** Switches Bluetooth off. False when this app may not. */
    suspend fun off(): Boolean
    /** Switches it on again, and waits until these headphones have connected (which the phone does by itself). */
    suspend fun on(mac: String?): Boolean
    suspend fun pauseMusic()
}

/** What the hub is told about how the user wants things. */
interface HubSettings {
    val name: String
    /** Headphones come to this phone when it starts to play. */
    val follow: Boolean
    /** The headphones that follow, if one pair was picked. */
    val headset: String?
    /** Headphones that say so over Bluetooth when they leave their case. */
    val announcing: Set<String>
    fun addAnnouncing(mac: String)
}

/**
 * Your devices together: which headphones are where, which speakers each of them plays on, and moving both between them.
 * The same rules as on Windows (Hub.cs).
 *
 * Headphones follow you: when something starts to play here, the device that has them pauses and lets go, and they connect
 * here. A call comes first, and the newest press of play wins, like AirPods. Nothing runs while nothing happens: devices
 * tell each other when something changes, and ask when a list is opened.
 */
class Hub(
    internal val s: HubSettings, internal val link: Link, internal val phones: Headphones, internal val known: KnownPeers, internal val scope: CoroutineScope,
) : SpeakerPeers {
    internal val gate = Any()
    internal val peers = ConcurrentHashMap<String, Peer>()
    @Volatile internal var local: List<Headset> = emptyList()

    var changed: () -> Unit = {}
    var notify: (News) -> Unit = {}

    /** The headphones being moved, and what's happening with them. */
    data class Move(
        val mac: String, val text: String, val quiet: Boolean,
        /** They've left; it only isn't known yet that they arrived. No reason to wait before taking them back. */
        val left: Boolean = false,
    )
    @Volatile var moving: Move? = null
        internal set

    internal class Answers {
        val ok = CompletableDeferred<Unit>()
        val done = CompletableDeferred<String>()
    }
    internal val pending = HashMap<String, Answers>()
    /** Requests answered lately and what was said: the asker repeats until it hears back. */
    internal val handled = HashMap<String, String>()

    @Volatile internal var playing = false
    @Volatile var inCall = false
        internal set
    @Volatile internal var lettingGo = false
    @Volatile private var open = false
    @Volatile internal var stoppedAt = NEVER
    @Volatile internal var suppressUntil = 0L
    @Volatile internal var startedAt = NEVER
    @Volatile private var watchedUntil = 0L
    private var lastSaid = ""
    private var lastVolumes = ""
    private var say: Job? = null
    private var list: Job? = null
    private var check: Job? = null

    init {
        for ((id, p) in known.all()) peers[id] = Peer(id, p.name, p.plat)
        link.macs = { local.map { it.mac } }
        link.received = ::onMessage
        link.headsetHeard = ::onHeadsetHeard
        link.networkChanged = { ask(); changed() }
        scope.launch { readHeadphones(); ask() }
    }

    internal val now get() = SystemClock.elapsedRealtime()

    // ------------------------------------------------------------------------------ how things are

    val headsets get() = local
    /** One of your devices has the wrong time by this much (ms), so its messages can't be told from recorded ones. */
    val clockOff get() = link.clockOff

    /** Your other devices: those here first. */
    fun peers(): List<Peer> = peers.values.filter { it.name.isNotEmpty() }.sortedWith(compareByDescending<Peer> { it.here }.thenBy { it.name })

    /** The device that has the headphones, as far as is known. */
    fun ownerOf(mac: String): Peer? = peers.values.filter { it.has(mac) }.maxByOrNull { it.heard }

    /** The headphones that follow you: the pair picked in the settings, else the one in use. */
    val following: Headset?
        get() {
            val worn = local.filter { it.worn }
            return worn.firstOrNull { it.mac == s.headset } ?: worn.firstOrNull { it.connected } ?: worn.firstOrNull { ownerOf(it.mac) != null } ?: worn.firstOrNull()
        }

    /** Something connected or disconnected over Bluetooth: maybe headphones. */
    fun headphonesChanged(after: Long = 400) {
        synchronized(gate) {
            list?.cancel()
            list = scope.launch { delay(after); readHeadphones() }
        }
    }

    internal fun readHeadphones() {
        val now = runCatching { phones.list() }.getOrElse { Log.w(TAG, "headphones: $it"); return }
        if (now == local) return
        local = now
        sayIt()
        updateListening()
        changed()
    }

    /**
     * Bluetooth is listened to only while headphones are connected here that a device which isn't on this Wi-Fi may want, or
     * while a list is open. Then it's also checked every few minutes whether the others are still here.
     */
    internal fun updateListening() {
        val worn = local.any { it.worn && it.connected }
        val away = peers.values.any { !it.here && it.name.isNotEmpty() }
        val waiting = open || moving != null
        link.listen(away && (worn && s.follow || waiting), waiting)
        val every = if (peers.isEmpty()) 0L else if (open) 8_000L else if (worn) 180_000L else 0L
        synchronized(gate) {
            check?.cancel()
            check = if (every > 0) scope.launch { delay(every); ask() } else null
        }
    }

    /** A list is on screen (or gone again): ask the others how things are, and hear of every change. */
    fun watch(on: Boolean) {
        open = on
        link.open(on)
        if (on) { headphonesChanged(0); ask() }
        updateListening()
    }

    // ------------------------------------------------------------------------------ telling each other

    private fun hello(ask: Boolean = false): JSONObject {
        val hs = JSONArray()
        for (h in local) hs.put(JSONObject().put("h", h.mac).put("n", h.name).put("c", h.connected))
        val m = JSONObject().put("type", "hello").put("name", s.name).put("plat", "android").put("playing", playing).put("call", inCall).put("hs", hs).put("sp", speakersJson())
        if (ask) m.put("ask", true)
        return m
    }

    /** Something changed here: the others hear it in a moment, once for several changes. */
    internal fun sayIt() {
        synchronized(gate) {
            say?.cancel()
            say = scope.launch { delay(60); sayNow() }
        }
    }

    private suspend fun sayNow() {
        val m = hello()
        val sp = m.getJSONArray("sp")
        val volumes = sp.toString()
        // A volume alone is only news to someone who has the list open
        for (i in 0 until sp.length()) sp.getJSONObject(i).remove("v")
        val state = m.toString()
        val news = synchronized(gate) {
            if (state == lastSaid && (volumes == lastVolumes || now > watchedUntil)) return
            (state != lastSaid).also { lastSaid = state; lastVolumes = volumes }
        }
        if (peers.isEmpty()) return
        link.tell(hello())
        // Wi-Fi may lose one; it would only be missed until the next list is opened, but that looks wrong
        if (news) { delay(400); link.tell(hello()) }
    }

    /** Asks every device how things are. Those that don't answer aren't here. */
    fun ask() {
        val at = now
        link.tell(hello(ask = true))
        if (open && peers.values.any { !it.here }) link.tell(JSONObject().put("type", "who"), nearby = true)
        scope.launch {
            delay(700)
            if (peers.values.any { it.heard < at }) link.tell(hello(ask = true))
            delay(1300)
            var gone = false
            for (p in peers.values) if (p.here && p.heard < at) gone = change(p.id) { if (it.heard < at) it.away() else it } || gone
            updateListening()
            if (gone) changed()
        }
    }

    internal fun Peer.away() = copy(here = false, speakers = emptyList(), playing = false)

    internal fun change(id: String, how: (Peer) -> Peer): Boolean {
        var did = false
        peers.computeIfPresent(id) { _, old -> how(old).also { did = it != old } }
        return did
    }

    internal fun onMessage(m: JSONObject, via: Via) {
        val type = m.optString("type")
        val id = m.getString("from")
        val isNew = !peers.containsKey(id)
        peers.putIfAbsent(id, Peer(id))
        val wasHere = peers[id]?.here == true
        change(id) { it.copy(heard = now, here = via == Via.WIFI || it.here) }
        if (!wasHere && via == Via.WIFI) updateListening()
        when (type) {
            "hello" -> {
                if (via == Via.BLUETOOTH) {
                    val here = m.optString("hc").ifEmpty { null }
                    change(id) { p -> p.copy(playing = m.optBoolean("playing"), call = m.optBoolean("call"), headsets = (p.headsets.keys + listOfNotNull(here)).associateWith { it == here }) }
                } else {
                    readHello(m, id)
                    if (m.optBoolean("ask")) {
                        watchedUntil = now + 20_000
                        link.send(hello(), id)
                    } else if (isNew) link.send(hello(ask = true), id)
                }
                changed()
            }
            "who" -> if (local.any { it.worn && it.connected }) link.send(hello(), id, nearby = via == Via.BLUETOOTH)
            "bye" -> { change(id) { it.away() }; changed() }
            "want" -> scope.launch { peers[id]?.let { onWant(m, it, via) } }
            "ok", "released", "busy" -> {
                val a = synchronized(gate) { pending[m.optString("id")] } ?: return
                a.ok.complete(Unit)
                if (type != "ok") a.done.complete(type)
            }
            else -> peers[id]?.let { onSpeakerMessage(type, m, it, via) }
        }
    }

    private fun readHello(m: JSONObject, id: String) {
        val hs = HashMap<String, Boolean>()
        for (h in m.optJSONArray("hs").objects(32)) h.optString("h").takeIf { it.length == 12 }?.let { hs[it.uppercase()] = h.optBoolean("c") }
        val name = (m.opt("name") as? String)?.take(60)?.ifBlank { null } ?: "Device"
        val plat = (m.opt("plat") as? String).orEmpty().take(60)
        change(id) { it.copy(name = name, plat = plat, playing = m.optBoolean("playing"), call = m.optBoolean("call"), headsets = hs, speakers = readSpeakers(m)) }
        val k = known[id]
        if (k?.name == name && k.plat == plat) return
        // One with the same name that isn't here is the same device set up again: don't keep it twice
        for ((old, o) in known.all()) if (old != id && o.name == name && o.plat == plat && peers[old]?.here != true) { known.change(old, null); peers.remove(old) }
        known.change(id, KnownPeer(name, plat, k?.address))
        Log.i(TAG, "devices: $name ($plat)")
    }

    /** This phone's name changed. */
    fun nameChanged() = sayIt()
    /** Whether headphones follow, or which. */
    fun settingsChanged() { updateListening(); changed() }

    /** Another pair code: another family of devices. */
    fun codeChanged(code: String) {
        link.codeChanged(code) // first: after it, no message from the old ones can bring them back
        known.clear()
        peers.clear()
        ask()
        changed()
    }

    /** Forgets a device of yours that's gone for good. */
    fun forget(id: String) {
        known.change(id, null)
        peers.remove(id)
        changed()
    }

    fun close() {
        if (!peers.isEmpty()) link.tell(JSONObject().put("type", "bye"))
        synchronized(gate) { say?.cancel(); list?.cancel(); check?.cancel() }
        link.close()
    }

    // ------------------------------------------------------------------------------ speakers (SpeakerPeers), see HubSpeakers.kt

    /** The speaker engine answers for this phone's speakers. */
    @Volatile var speakers: SpeakersOfThisPhone? = null
    internal val sentVolumes = HashMap<String, Pair<Int, Long>>()

    override fun playingOn(ids: Collection<String>): PeerSpeaker? {
        for (p in peers.values) if (p.here) p.speakers.firstOrNull { it.ids.any(ids::contains) }?.let { return PeerSpeaker(p.id, p.name, it.volume) }
        return null
    }
    override fun setVolume(peerId: String, ids: Collection<String>, volume: Int) = sendVolume(peerId, ids, volume)
    override suspend fun letGo(peerId: String, ids: Collection<String>): Boolean = askForSpeaker(peerId, ids)
    override fun speakersChanged() = sayIt()

    companion object {
        internal const val TAG = "SoundBeam"
        internal const val NEVER = Long.MIN_VALUE / 2
        /** A device on the same Wi-Fi answers within this time (ms), or it isn't there. */
        internal const val ANSWER_WITHIN = 1_200L
        /** Over Bluetooth it takes longer: phones listen one second in four. */
        internal const val ANSWER_NEARBY = 5_000L
        /** Letting go of headphones can take a PC this long. */
        internal const val LET_GO_WITHIN = 12_000L
    }
}

internal fun JSONArray?.objects(most: Int): List<JSONObject> = if (this == null) emptyList() else (0 until minOf(length(), most)).mapNotNull { optJSONObject(it) }
