package dev.soundbeam.handoff

import android.content.Context
import android.net.ConnectivityManager
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.net.wifi.WifiManager
import android.util.Log
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.NetworkInterface
import java.net.SocketException
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicLong
import kotlin.concurrent.thread

/** How a message came. */
enum class Via { WIFI, BLUETOOTH }

/** Carries messages between your devices ([Net]; the tests join two hubs with a pretend one). */
interface Link {
    val selfId: String
    /** A message for this device, checked and never twice. */
    var received: (JSONObject, Via) -> Unit
    /** Joined or left a network. */
    var networkChanged: () -> Unit
    /** Headphones that just came out of their case were heard (see [watchFor]). */
    var headsetHeard: (String) -> Unit
    /** The headphones this phone knows, to read which ones a Bluetooth message means. */
    var macs: () -> List<String>
    /** @param nearby over Bluetooth too, for devices that aren't on this network */
    fun tell(m: JSONObject, nearby: Boolean = false)
    fun send(m: JSONObject, to: String, nearby: Boolean = false)
    /** Listens for Bluetooth messages; [eager] while someone waits for the answer. */
    fun listen(nearby: Boolean, eager: Boolean)
    fun watchFor(headsets: List<String>)
    /** A list is open: devices met for the first time have to be heard too. */
    fun open(on: Boolean)
    /** Another pair code. When this returns, no message from the old family is under way any more. */
    fun codeChanged(code: String)
    /** A device whose clock is so far off (ms) that its messages look old, or null. */
    val clockOff: Long?
    fun close()
}

/** A device of yours this phone has met, kept between starts. */
data class KnownPeer(val name: String, val plat: String, val address: String?)

/** The devices met with this pair code. */
class KnownPeers(private val load: () -> String?, private val save: (String) -> Unit) {
    private val all = LinkedHashMap<String, KnownPeer>()

    init {
        runCatching {
            val j = JSONObject(load() ?: "{}")
            for (id in j.keys()) j.getJSONObject(id).let { all[id] = KnownPeer(it.optString("name"), it.optString("plat"), it.optString("at").ifEmpty { null }) }
        }
    }

    @Synchronized fun all(): Map<String, KnownPeer> = LinkedHashMap(all)
    @Synchronized operator fun get(id: String) = all[id]
    @Synchronized fun change(id: String, p: KnownPeer?) {
        if (all[id] == p) return
        if (p == null) all.remove(id) else all[id] = p
        write()
    }
    @Synchronized fun clear() { all.clear(); write() }

    private fun write() {
        val j = JSONObject()
        for ((id, p) in all) j.put(id, JSONObject().put("name", p.name).put("plat", p.plat).also { o -> p.address?.let { o.put("at", it) } })
        save(j.toString())
    }
}

/**
 * Carries messages between your devices: straight from one to the other over Wi-Fi (UDP port 47810), and the few that a
 * headphone handoff needs over Bluetooth too ([Beacons]). No server is involved, and nothing is sent while nothing changes
 * and no list is open. The thread that listens sleeps until something arrives.
 */
class Net(
    private val ctx: Context?, override val selfId: String, code: String, private val known: KnownPeers, private val scope: CoroutineScope,
    port: Int = Proto.PORT, bind: InetAddress? = null, private val beacons: Beacons? = null,
    /** Where broadcasts go (tests: only this computer). */
    private val everyone: () -> List<InetAddress> = ::broadcastAddresses,
) : Link {
    override var received: (JSONObject, Via) -> Unit = { _, _ -> }
    override var networkChanged: () -> Unit = {}
    override var headsetHeard: (String) -> Unit = {}
    override var macs: () -> List<String> = { emptyList() }
    @Volatile override var clockOff: Long? = null
        private set
    private val clocks = Clocks()

    @Volatile private var keys = Proto.Keys(code)
    /** Held while a message is opened and dealt with, and while the keys change: so never both at once. */
    private val family = Any()
    private var closed = false
    private val seen = LinkedHashSet<String>()
    private val idByHash = ConcurrentHashMap<String, String>()
    /** Where each device was last heard. A sleeping phone's Wi-Fi drops broadcasts, not what's sent to it. */
    private val at = ConcurrentHashMap<String, InetSocketAddress>()
    private val number = AtomicLong(System.currentTimeMillis())
    @Volatile private var broadcast: List<InetAddress>? = null
    private var settle: Job? = null
    private val socket: DatagramSocket? = runCatching {
        val at = if (bind == null) InetSocketAddress(port) else InetSocketAddress(bind, port)
        DatagramSocket(null).also { it.reuseAddress = true; it.broadcast = true; it.bind(at) }
    }.onFailure { Log.w(TAG, "link: ${it.message}") }.getOrNull()
    private val lock = (ctx?.applicationContext?.getSystemService(Context.WIFI_SERVICE) as? WifiManager)?.createMulticastLock("soundbeam")?.apply { setReferenceCounted(false) }
    private val cm = ctx?.getSystemService(ConnectivityManager::class.java)
    private val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onAvailable(n: Network) = changed()
        override fun onLost(n: Network) = changed()
    }

    init {
        for ((id, p) in known.all()) p.address?.let(::parse)?.let { at[id] = it }
        beacons?.use(keys, selfId)
        beacons?.heard = { b -> hear(Via.BLUETOOTH, null) { Proto.readBeacon(keys, selfId, b, ::idOf, macs()) } }
        beacons?.addressHeard = { headsetHeard(it) }
        if (socket != null) thread(isDaemon = true, name = "your-devices") { listenLoop(socket) }
        runCatching {
            cm?.registerNetworkCallback(NetworkRequest.Builder().addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
                .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET).removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET).build(), callback)
        }
    }

    private fun parse(s: String) = s.split(':').takeIf { it.size == 2 }?.let { (h, p) ->
        if (dev.soundbeam.core.ReconnectRules.ipv4(h) == null) null else p.toIntOrNull()?.let { InetSocketAddress(h, it) }
    }

    @Synchronized private fun changed() {
        broadcast = null
        settle?.cancel()
        settle = scope.launch {
            delay(1200)
            broadcast = null
            networkChanged()
        }
    }

    override fun codeChanged(code: String) {
        val new = Proto.Keys(code) // takes a moment
        synchronized(family) {
            keys = new
            at.clear()
            idByHash.clear()
        }
        beacons?.use(new, selfId)
    }

    override fun listen(nearby: Boolean, eager: Boolean) { beacons?.listen(nearby, eager) }
    override fun watchFor(headsets: List<String>) { beacons?.watch(headsets) }
    /** Hearing broadcasts keeps Wi-Fi awake, so only while a list is open: devices met before are written to directly. */
    override fun open(on: Boolean) { runCatching { if (on) lock?.acquire() else lock?.release() } }

    private fun idOf(hash: String): String? = idByHash[hash] ?: run {
        known.all().keys.forEach { idByHash.putIfAbsent(Proto.hashText(it), it) }
        idByHash[hash]
    }

    // ------------------------------------------------------------------------------ sending

    private fun pack(m: JSONObject) = Proto.seal(keys, m.put("from", selfId).put("seq", number.incrementAndGet()).put("ts", System.currentTimeMillis()).toString())

    /** Android allows no network calls on the main thread, so everything goes out from the background, in order. */
    private fun out(m: JSONObject, to: () -> List<InetSocketAddress>) {
        val s = socket ?: return
        val copy = JSONObject(m.toString())
        synchronized(outQueue) { outQueue.addLast { val p = pack(copy); to().forEach { a -> runCatching { s.send(DatagramPacket(p, p.size, a)) } } } }
        scope.launch { synchronized(sending) { synchronized(outQueue) { outQueue.removeFirstOrNull() }?.invoke() } }
    }
    private val outQueue = ArrayDeque<() -> Unit>()
    private val sending = Any()

    private fun all() = (broadcast ?: everyone().also { broadcast = it }).map { InetSocketAddress(it, Proto.PORT) }

    /** To everyone on this network, and straight to the devices met before. */
    override fun tell(m: JSONObject, nearby: Boolean) {
        out(m) { all() + at.values }
        if (nearby) beacons?.say(m)
    }

    override fun send(m: JSONObject, to: String, nearby: Boolean) {
        m.put("to", to)
        out(m) { at[to]?.let { listOf(it) } ?: all() }
        if (nearby) beacons?.say(m)
    }

    // ------------------------------------------------------------------------------ receiving

    private fun listenLoop(s: DatagramSocket) {
        val buf = ByteArray(65536)
        while (!s.isClosed) {
            try {
                val p = DatagramPacket(buf, buf.size)
                s.receive(p)
                hear(Via.WIFI, InetSocketAddress(p.address, p.port)) { Proto.open(keys, buf, p.length)?.let { JSONObject(it) } }
            } catch (e: SocketException) {
                if (s.isClosed) return
            } catch (e: Exception) {
                Log.i(TAG, "link: ${e.message}")
            }
        }
    }

    private fun hear(via: Via, from: InetSocketAddress?, open: () -> JSONObject?) = synchronized(family) {
        try { if (!closed) open()?.let { deliver(it, via, from) } } catch (e: Exception) { Log.i(TAG, "link: ${e.message}") }
    }

    private fun deliver(m: JSONObject, via: Via, from: InetSocketAddress?) {
        val id = m.optString("from")
        if (id.isEmpty() || id.length >= 64 || id == selfId) return
        idByHash[Proto.hashText(id)] = id
        if (m.has("to") && m.optString("to") != selfId) return
        if (via == Via.WIFI) {
            val counts = clocks.counts(id, System.currentTimeMillis() - m.optLong("ts"), System.nanoTime() / 1e9)
            val off = clocks.off
            if (clockOff == null && off != null) Log.i(TAG, "link: a device's clock is off by ${off / 60_000} minutes: its messages can't be told from old ones")
            clockOff = off
            if (!counts) return
        }
        val key = "$id:${m.optLong("seq")}:${m.optString("type")}"
        synchronized(seen) {
            if (!seen.add(key)) return
            if (seen.size > 2000) seen.iterator().run { next(); remove() }
        }
        // Only now: a recorded message sent again from elsewhere mustn't change where the device is
        if (from != null) {
            at[id] = from
            known[id]?.let { known.change(id, it.copy(address = "${from.address.hostAddress}:${from.port}")) }
        }
        received(m, via)
    }

    override fun close() {
        synchronized(family) { closed = true }
        runCatching { cm?.unregisterNetworkCallback(callback) }
        // What was still to be said (a goodbye) goes out first
        thread(isDaemon = true) { Thread.sleep(200); socket?.close() }
        open(false)
        beacons?.close()
    }

    companion object {
        private const val TAG = "SoundBeam"

        /** The broadcast address of every network this phone is on that isn't mobile data or a VPN. */
        fun broadcastAddresses(): List<InetAddress> = runCatching {
            val mine = NetworkInterface.getNetworkInterfaces().toList().filter { n ->
                runCatching { n.isUp && !n.isLoopback && !n.isPointToPoint }.getOrDefault(false) && listOf("rmnet", "ccmni", "dummy", "tun", "ppp").none { n.name.startsWith(it) }
            }.flatMap { n -> n.interfaceAddresses.mapNotNull { it.broadcast } }
            (listOf(InetAddress.getByName("255.255.255.255")) + mine).distinct()
        }.getOrDefault(emptyList())
    }
}
