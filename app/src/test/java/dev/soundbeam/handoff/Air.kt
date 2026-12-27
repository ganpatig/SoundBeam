package dev.soundbeam.handoff

import dev.soundbeam.clock
import dev.soundbeam.until
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import org.json.JSONObject
import org.junit.Assert.assertEquals
import java.io.Closeable
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicInteger
import kotlin.random.Random

const val BUDS = "A1B2C3D4E5F6"
const val CODE = "K7Q2-M9XP-4HDT"

/**
 * The air between your devices: a pretend Wi-Fi and Bluetooth that several hubs share. Every message goes through the real
 * encryption and the real, very short Bluetooth form, so what's lost there is lost here too. The same as PretendAir.cs.
 */
class Air : Closeable {
    private val radios = CopyOnWriteArrayList<Radio>()
    /** Decides which messages never arrive: (type, how many of that type were sent before). */
    @Volatile var loses: (String, Int) -> Boolean = { _, _ -> false }
    private val sent = HashMap<String, Int>()
    val messages = AtomicInteger()
    val beacons = AtomicInteger()
    private val timer = Executors.newScheduledThreadPool(3) { Thread(it, "air").apply { isDaemon = true } }

    fun join(id: String, code: String = CODE) = Radio(id, code).also { radios += it }

    private fun lost(m: JSONObject) = synchronized(sent) {
        val type = m.optString("type")
        val n = sent[type] ?: 0
        sent[type] = n + 1
        loses(type, n)
    }

    override fun close() { timer.shutdownNow() }

    inner class Radio(override val selfId: String, code: String) : Link {
        @Volatile private var keys = Proto.Keys(code)
        private val family = Any() // as in Net
        private val seen = HashSet<String>()
        private var number = Random.nextLong(1_000_000)
        override var received: (JSONObject, Via) -> Unit = { _, _ -> }
        override var networkChanged: () -> Unit = {}
        override var headsetHeard: (String) -> Unit = {}
        override var macs: () -> List<String> = { emptyList() }
        override val clockOff: Long? = null
        /** Which Wi-Fi it's on (null: none). */
        @Volatile var wifi: String? = "home"
        @Volatile var bluetooth = true
        @Volatile var asleep = false
        @Volatile var listening = false
        @Volatile var watched: List<String> = emptyList()
        /** What it says it is, if not a phone. */
        @Volatile var plat: String? = null

        override fun tell(m: JSONObject, nearby: Boolean) = go(m, nearby)
        override fun send(m: JSONObject, to: String, nearby: Boolean) = go(m.put("to", to), nearby)

        private fun go(m: JSONObject, nearby: Boolean) {
            if (asleep) return
            val n = synchronized(seen) { ++number }
            m.put("from", selfId).put("seq", n).put("ts", System.currentTimeMillis())
            plat?.let { if (m.has("plat")) m.put("plat", it) }
            val packet = Proto.seal(keys, m.toString())
            val beacon = if (nearby && bluetooth) Proto.beacon(keys, selfId, n.toInt() and 0xFFFF, m) else null
            messages.incrementAndGet()
            if (beacon != null) beacons.incrementAndGet()
            if (lost(m)) return
            for (r in radios) if (r !== this && !r.asleep) {
                if (wifi != null && r.wifi == wifi) later(4) { if (r.wifi == wifi) r.hearPacket(packet) }
                else if (beacon != null && r.listening && r.bluetooth) later(150) { if (r.bluetooth) r.hearBeacon(beacon) }
            }
        }

        private fun later(ms: Long, what: () -> Unit) { runCatching { timer.schedule({ runCatching(what).onFailure { it.printStackTrace() } }, ms, TimeUnit.MILLISECONDS) } }

        private fun hearPacket(p: ByteArray) = synchronized(family) { Proto.open(keys, p)?.let { hear(JSONObject(it), Via.WIFI) } }
        private fun hearBeacon(b: ByteArray) = synchronized(family) {
            Proto.readBeacon(keys, selfId, b, { hash -> radios.map { it.selfId }.firstOrNull { Proto.hashText(it) == hash } }, macs())?.let { hear(it, Via.BLUETOOTH) }
        }

        private fun hear(m: JSONObject, via: Via) {
            if (m.has("to") && m.optString("to") != selfId) return
            synchronized(seen) { if (!seen.add("${m.optString("from")}:${m.optLong("seq")}:${m.optString("type")}")) return }
            received(m, via)
        }

        fun move(to: String?) { wifi = to; networkChanged() }
        fun headsetWakes(mac: String) { if (mac in watched) headsetHeard(mac) }
        override fun listen(nearby: Boolean, eager: Boolean) { listening = nearby }
        override fun watchFor(headsets: List<String>) { watched = headsets }
        override fun open(on: Boolean) {}
        override fun codeChanged(code: String) { val new = Proto.Keys(code); synchronized(family) { keys = new } }
        override fun close() { asleep = true }
    }
}

/** A pair of Bluetooth headphones that only connects to one device at a time, as most do. */
class PretendBuds(val mac: String = BUDS, val name: String = "Buds", val worn: Boolean = true) {
    @Volatile var on: PretendDevice? = null
    @Volatile var inCase = false
    val connects = AtomicInteger()
}

/**
 * A phone or PC with SoundBeam: a hub, headphones and something that plays.
 * @param restarts Android doesn't let the app connect or disconnect them, only switch Bluetooth off and on
 */
class PretendDevice(air: Air, name: String, private vararg val buds: PretendBuds, val restarts: Boolean = false) : Closeable {
    val radio = air.join("id-$name")
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    @Volatile var follows = true
    val announcing = CopyOnWriteArrayList<String>()
    val news = CopyOnWriteArrayList<News>()
    val lastNews get() = news.lastOrNull()?.let { "${it.title}: ${it.text}" }.orEmpty()
    @Volatile var playing = false
    @Volatile var onSpeakers = false
    /** It made a sound out loud after its headphones were gone. */
    @Volatile var playedOutLoud = false
    val restartsDone = AtomicInteger()

    private val phones = object : Headphones {
        override fun list() = buds.map { Headset(it.mac, it.name, it.on === this@PretendDevice, it.worn) }
        override val onlyByRestart = restarts
        override suspend fun connect(mac: String): Boolean {
            if (restarts) return false
            delay(150)
            return attach(mac)
        }
        override suspend fun disconnect(mac: String): Boolean {
            if (restarts) return false
            delay(120)
            detach { it.mac == mac }
            return true
        }
        override suspend fun off(): Boolean {
            if (!restarts) return false
            restartsDone.incrementAndGet()
            delay(80)
            radio.bluetooth = false
            detach { true }
            return true
        }
        override suspend fun on(mac: String?): Boolean {
            delay(200)
            radio.bluetooth = true
            // The phone connects by itself to what's there, a while later
            delay(500)
            for (b in buds) if (mac == null || b.mac == mac) attach(b.mac)
            return mac == null || buds.first { it.mac == mac }.on === this@PretendDevice
        }
        override suspend fun pauseMusic() { playing = false; hub.setPlaying(false) }
    }

    private fun attach(mac: String): Boolean {
        val b = buds.first { it.mac == mac }
        synchronized(b) {
            if (b.inCase || b.on != null && b.on !== this) return false
            if (b.on == null) b.connects.incrementAndGet()
            b.on = this
        }
        hub.headphonesChanged(50)
        return true
    }

    private fun detach(which: (PretendBuds) -> Boolean) {
        for (b in buds) if (which(b) && b.on === this) {
            if (playing) playedOutLoud = true // it carries on from the device's own speaker
            b.on = null
        }
        hub.headphonesChanged(50)
    }

    private var store: String? = null
    val hub: Hub = Hub(object : HubSettings {
        override val name = name
        override val follow get() = follows
        override val headset: String? = null
        override val announcing get() = this@PretendDevice.announcing.toSet()
        override fun addAnnouncing(mac: String) { this@PretendDevice.announcing.addIfAbsent(mac) }
    }, radio, phones, KnownPeers({ store }, { store = it }), scope).apply {
        notify = { news += it }
        speakers = object : SpeakersOfThisPhone {
            override val here = emptyList<dev.soundbeam.core.SpeakerHere>()
            override val soundOnSpeakers get() = onSpeakers
            override fun peerSetsVolume(ids: Collection<String>, volume: Int) {}
            override suspend fun peerTakes(ids: Collection<String>, deviceName: String) = false
        }
    }

    fun play() {
        playing = true
        hub.playbackStarted()
        hub.setPlaying(true)
    }

    /** Someone chooses them in the list. */
    fun take(mac: String, works: Boolean = true) {
        until("nothing moves") { hub.moving == null }
        var ok: Boolean? = null
        scope.launch { ok = hub.bring(mac) }
        until("they came or didn't", 12.0) { ok != null }
        assertEquals(works, ok)
    }

    fun knows(name: String) = hub.peers().any { it.name == name && it.here }

    override fun close() { hub.close(); scope.cancel() }
}

/** How long it takes until it's so (seconds). */
fun took(what: String, seconds: Double, start: () -> Unit, so: () -> Boolean): Double {
    val at = clock()
    start()
    until(what, seconds, so)
    return clock() - at
}
