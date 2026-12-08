package dev.soundbeam

import android.content.Context
import android.content.SharedPreferences
import android.media.session.MediaController
import dev.soundbeam.airplay.Crypto
import dev.soundbeam.airplay.PairedAccessory
import dev.soundbeam.airplay.PairingIdentity
import dev.soundbeam.airplay.hexToBytes
import dev.soundbeam.airplay.toHex
import dev.soundbeam.audio.CHANNELS
import dev.soundbeam.audio.Equalizer
import dev.soundbeam.audio.SAMPLE_RATE
import dev.soundbeam.core.Device
import dev.soundbeam.core.Discovery
import dev.soundbeam.core.NowPlaying
import dev.soundbeam.core.OutputState
import dev.soundbeam.core.SpeakerGroup
import dev.soundbeam.core.StreamSession
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject

/** Process-wide app state shared by the UI, [CaptureService] and the outputs. */
object Engine {
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val equalizer = Equalizer(SAMPLE_RATE, CHANNELS)

    // discovery & selection
    val devices = MutableStateFlow<List<Device>>(emptyList())
    val scanning = MutableStateFlow(false)
    val selected = MutableStateFlow<Set<String>>(emptySet())
    val volumes = MutableStateFlow<Map<String, Int>>(emptyMap())
    val delays = MutableStateFlow<Map<String, Int>>(emptyMap())
    val outputStates = MutableStateFlow<Map<String, OutputState>>(emptyMap())
    /** Connection type the user picked per speaker (group key -> device id). */
    val via = MutableStateFlow<Map<String, String>>(emptyMap())

    // first-run hints
    val welcomeSeen = MutableStateFlow(true)
    val captureExplained = MutableStateFlow(true)

    // stream
    val running = MutableStateFlow(false)
    val httpEnabled = MutableStateFlow(false)
    val saveEnabled = MutableStateFlow(false)
    val streamUrls = MutableStateFlow<List<String>>(emptyList())
    val status = MutableStateFlow("")
    val eqGains = MutableStateFlow(List(10) { 0f })
    /** AirPlay buffer. 0.7 s is a good balance on home Wi-Fi (was 2 s in 0.2.x). */
    val airplayLatencyMs = MutableStateFlow(DEFAULT_AIRPLAY_LATENCY)
    const val DEFAULT_AIRPLAY_LATENCY = 500

    /** This phone's name: the one set in SoundBeam, else the phone's own (shown to friends in Watch Together and to
     *  your other devices for headphone switching). */
    var phoneName: String = android.os.Build.MODEL
        internal set
    private var systemName: String = android.os.Build.MODEL

    // now playing
    val nowPlaying = MutableStateFlow<NowPlaying?>(null)
    val notificationAccess = MutableStateFlow(false)
    @Volatile var mediaController: MediaController? = null

    // AirPlay PIN pairing
    val pinRequest = MutableStateFlow<Device?>(null)
    private var pinAnswer: CompletableDeferred<String?>? = null

    @Volatile var session: StreamSession? = null

    private lateinit var prefs: SharedPreferences
    private var initialised = false

    fun init(ctx: Context) {
        if (initialised) return
        initialised = true
        prefs = ctx.getSharedPreferences("soundbeam", Context.MODE_PRIVATE)
        httpEnabled.value = prefs.getBoolean("http", false)
        saveEnabled.value = prefs.getBoolean("save", false)
        // 0.4.x stored 700 ms as its default; move those users to the new, quicker default
        airplayLatencyMs.value = prefs.getInt("airplayLatencyMs", DEFAULT_AIRPLAY_LATENCY).let { if (it == 700) DEFAULT_AIRPLAY_LATENCY else it }
        systemName = runCatching {
            android.provider.Settings.Global.getString(ctx.contentResolver, "device_name")
        }.getOrNull()?.takeIf { it.isNotBlank() } ?: android.os.Build.MODEL
        phoneName = prefs.getString("phoneName", null)?.takeIf { it.isNotBlank() } ?: systemName
        selected.value = prefs.getStringSet("selected", emptySet())!!.toSet()
        volumes.value = readIntMap("volumes")
        delays.value = readIntMap("delays")
        via.value = runCatching {
            val j = JSONObject(prefs.getString("via", "{}")!!)
            j.keys().asSequence().associateWith { j.getString(it) }
        }.getOrDefault(emptyMap())
        welcomeSeen.value = prefs.getBoolean("welcomeSeen", false)
        captureExplained.value = prefs.getBoolean("captureExplained", false)
        prefs.getString("eq", null)?.split(",")?.mapNotNull { it.toFloatOrNull() }
            ?.takeIf { it.size == 10 }?.let { setEq(it) }
    }

    private fun readIntMap(key: String): Map<String, Int> {
        val j = runCatching { JSONObject(prefs.getString(key, "{}")!!) }.getOrNull() ?: return emptyMap()
        return j.keys().asSequence().associateWith { j.optInt(it) }
    }

    private fun writeIntMap(key: String, m: Map<String, Int>) {
        prefs.edit().putString(key, JSONObject(m as Map<*, *>).toString()).apply()
    }

    // ------------------------------------------------------------------------------ discovery

    fun scan(ctx: Context) {
        if (scanning.value) return
        scanning.value = true
        status.value = "Scanning…"
        val app = ctx.applicationContext
        scope.launch {
            try {
                val found = Discovery.scan(app)
                // keep devices that are currently streaming even if they missed this scan
                val active = session?.activeDevices().orEmpty()
                devices.value = (found + active.filter { a -> found.none { it.id == a.id } })
                status.value = if (found.isEmpty()) "No receivers found on this network" else "Found ${found.size} receiver(s)"
            } catch (e: Exception) {
                status.value = "Scan failed: ${e.message}"
            } finally {
                scanning.value = false
            }
        }
    }

    // ------------------------------------------------------------------------------ selection

    fun toggleSelected(device: Device) = setSelected(device, device.id !in selected.value)

    fun setSelected(device: Device, on: Boolean) {
        if ((device.id in selected.value) == on) return
        val now = if (on) selected.value + device.id else selected.value - device.id
        selected.value = now
        prefs.edit().putStringSet("selected", now).apply()
        session?.let { s -> if (on) s.addOutput(device) else s.removeOutput(device.id) }
    }

    /** Switches a whole speaker on or off, using its chosen connection type. */
    fun toggleSpeaker(g: SpeakerGroup) {
        val on = g.options.filter { it.id in selected.value }
        if (on.isNotEmpty()) on.forEach { setSelected(it, false) } else setSelected(g.chosen, true)
    }

    /** Changes how a speaker is connected; if it is playing, it reconnects the new way. */
    fun chooseConnection(g: SpeakerGroup, device: Device) {
        via.value = via.value + (g.key to device.id)
        prefs.edit().putString("via", JSONObject(via.value as Map<*, *>).toString()).apply()
        val wasOn = g.options.any { it.id in selected.value }
        if (wasOn) {
            g.options.filter { it.id in selected.value && it.id != device.id }.forEach { setSelected(it, false) }
            setSelected(device, true)
        }
    }

    /** Blank: back to the phone's own name. */
    fun setPhoneName(name: String) {
        val n = name.trim()
        phoneName = n.ifEmpty { systemName }
        prefs.edit().apply { if (n.isEmpty()) remove("phoneName") else putString("phoneName", n) }.apply()
    }

    /**
     * Streaming this phone's sound to speakers or TVs right now. That sound is for the speakers, so headphone switching
     * leaves it alone. A friend's phone in Watch Together doesn't count: the sound here is still yours to hear.
     */
    fun speakersPlaying(): Boolean =
        running.value && session?.activeDevices()?.any { it.protocol != dev.soundbeam.core.Protocol.LIVE } == true

    fun markWelcomeSeen() {
        welcomeSeen.value = true
        prefs.edit().putBoolean("welcomeSeen", true).apply()
    }

    fun markCaptureExplained() {
        captureExplained.value = true
        prefs.edit().putBoolean("captureExplained", true).apply()
    }

    fun volumeFor(id: String) = volumes.value[id] ?: if (id.startsWith("live:")) 100 else 50

    fun delayFor(id: String) = delays.value[id] ?: 0

    private val volumePending = java.util.concurrent.ConcurrentHashMap<String, Int>()
    private val volumeSenders = java.util.concurrent.ConcurrentHashMap<String, kotlinx.coroutines.Job>()

    /**
     * Volume change while a slider is being dragged or a volume key is held: the UI updates at
     * once, and each speaker gets the newest value as soon as it has taken the previous one.
     */
    fun setVolumeLive(id: String, v: Int) {
        val vol = v.coerceIn(0, 100)
        volumes.value = volumes.value + (id to vol)
        volumePending[id] = vol
        if (volumeSenders[id]?.isActive == true) return
        volumeSenders[id] = scope.launch {
            while (true) {
                val next = volumePending.remove(id) ?: break
                // In order, one at a time: the next value goes out as soon as the speaker has this one
                session?.output(id)?.let { o -> runCatching { o.applyVolumeNow(next) } }
                kotlinx.coroutines.delay(30)
            }
            writeIntMap("volumes", volumes.value)
        }
    }

    /** Speakers that are playing right now (friends' phones excluded). */
    private fun activeVolumeIds(): List<String> =
        session?.activeDevices()?.filter { it.protocol != dev.soundbeam.core.Protocol.LIVE }?.map { it.id }.orEmpty()

    /** Average volume of the active speakers, for the system volume slider. */
    fun masterVolume(): Int {
        val ids = activeVolumeIds()
        return if (ids.isEmpty()) 50 else ids.map { volumeFor(it) }.average().toInt()
    }

    /** Moves every active speaker by [delta] percentage points (volume keys). */
    fun adjustAllVolumes(delta: Int) {
        activeVolumeIds().forEach { setVolumeLive(it, volumeFor(it) + delta) }
    }

    /** Shifts all active speakers so their average becomes [target], keeping their balance. */
    fun setMasterVolume(target: Int) = adjustAllVolumes(target - masterVolume())

    fun setVolume(id: String, v: Int) {
        volumes.value = volumes.value + (id to v)
        writeIntMap("volumes", volumes.value)
        session?.output(id)?.setVolume(v)
    }

    fun setDelay(id: String, ms: Int) {
        delays.value = delays.value + (id to ms)
        writeIntMap("delays", delays.value)
        session?.output(id)?.setDelayMs(ms)
    }

    /** Delay for HTTP clients, looked up by the address the receiver connects from. */
    fun delayForHost(host: String): Int {
        val ids = selected.value
        val d = devices.value.firstOrNull { it.id in ids && it.host == host } ?: return 0
        return delayFor(d.id)
    }

    fun setOutputState(id: String, state: OutputState?) {
        // Atomic: speakers reconnecting at the same moment must not overwrite each other's state
        outputStates.update { if (state == null) it - id else it + (id to state) }
    }

    // ------------------------------------------------------------------------------ settings

    fun setHttp(on: Boolean) {
        httpEnabled.value = on
        prefs.edit().putBoolean("http", on).apply()
    }

    fun setSave(on: Boolean) {
        saveEnabled.value = on
        prefs.edit().putBoolean("save", on).apply()
    }

    fun setAirplayLatency(ms: Int) {
        airplayLatencyMs.value = ms
        prefs.edit().putInt("airplayLatencyMs", ms).apply()
    }

    fun setEq(gains: List<Float>) {
        eqGains.value = gains
        equalizer.setGains(gains)
        if (initialised) prefs.edit().putString("eq", gains.joinToString(",")).apply()
    }

    // ------------------------------------------------------------------------------ media control

    /** Forwards a remote command (from an AriaCast receiver) to the app that is playing. */
    fun mediaCommand(action: String, positionMs: Long = -1) {
        val c = mediaController?.transportControls ?: return
        when (action.lowercase()) {
            "play" -> c.play()
            "pause" -> c.pause()
            "toggle", "play_pause" -> if (nowPlaying.value?.playing == true) c.pause() else c.play()
            "next" -> c.skipToNext()
            "previous" -> c.skipToPrevious()
            "stop" -> c.stop()
            "seek" -> if (positionMs >= 0) c.seekTo(positionMs)
        }
    }

    // ------------------------------------------------------------------------------ AirPlay identity

    @Synchronized
    fun airplayIdentity(): PairingIdentity {
        var id = prefs.getString("apId", null)
        var seed = prefs.getString("apSeed", null)
        if (id == null || seed == null) {
            id = Crypto.randomBytes(8).toHex().uppercase()
            seed = Crypto.randomBytes(32).toHex()
            prefs.edit().putString("apId", id).putString("apSeed", seed).apply()
        }
        return PairingIdentity(id, seed.hexToBytes())
    }

    fun airplayDeviceIdColon(): String =
        airplayIdentity().pairingId.takeLast(12).chunked(2).joinToString(":")

    fun airplayPairing(deviceId: String): PairedAccessory? {
        val s = prefs.getString("pair:$deviceId", null) ?: return null
        val (acc, pk) = s.split('|').takeIf { it.size == 2 } ?: return null
        return PairedAccessory(acc, pk.hexToBytes())
    }

    fun saveAirplayPairing(deviceId: String, a: PairedAccessory) {
        prefs.edit().putString("pair:$deviceId", "${a.accessoryId}|${a.publicKey.toHex()}").apply()
    }

    fun forgetAirplayPairing(deviceId: String) {
        prefs.edit().remove("pair:$deviceId").apply()
    }

    /** Blocks the calling (background) thread until the user enters the PIN shown on the receiver. */
    fun awaitPin(device: Device): String? {
        val d = CompletableDeferred<String?>()
        synchronized(this) {
            pinAnswer?.complete(null)
            pinAnswer = d
        }
        pinRequest.value = device
        return runBlocking { withTimeoutOrNull(180_000) { d.await() } }.also {
            if (pinRequest.value?.id == device.id) pinRequest.value = null
        }
    }

    fun submitPin(pin: String?) {
        pinRequest.value = null
        synchronized(this) {
            pinAnswer?.complete(pin?.trim()?.takeIf { it.isNotEmpty() })
            pinAnswer = null
        }
    }
}
