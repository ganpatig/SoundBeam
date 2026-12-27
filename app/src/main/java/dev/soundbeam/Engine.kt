package dev.soundbeam

import android.annotation.SuppressLint
import android.content.Context
import android.content.SharedPreferences
import android.media.session.MediaController
import android.os.Build
import android.os.Environment
import android.os.Handler
import android.os.Looper
import android.provider.Settings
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
import dev.soundbeam.core.EngineParts
import dev.soundbeam.core.Extras
import dev.soundbeam.core.NetworkSession
import dev.soundbeam.core.NowPlaying
import dev.soundbeam.core.SessionApp
import dev.soundbeam.core.SpeakerEngine
import dev.soundbeam.core.SpeakerStore
import dev.soundbeam.handoff.Devices
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull

/**
 * What the whole app shares: its settings, what's playing, the speakers, your other devices, and the list that shows them.
 * It only holds these together; what they do is in their own classes.
 */
@SuppressLint("StaticFieldLeak") // the application's context lives as long as the process
object Engine : SessionApp {
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val equalizer = Equalizer(SAMPLE_RATE, CHANNELS)
    private val main = Handler(Looper.getMainLooper())
    private lateinit var app: Context
    private lateinit var prefs: SharedPreferences
    private var ready = false

    lateinit var speakers: SpeakerEngine
        private set
    lateinit var extras: Extras
        private set
    lateinit var keys: VolumeKeys
        private set
    lateinit var home: Home
        private set

    /** The screen that's open: Android's question whether SoundBeam may hear this phone's sound needs one. */
    @Volatile var asker: (() -> Unit)? = null

    fun init(ctx: Context) = synchronized(this) {
        if (ready) return@synchronized
        ready = true
        app = ctx.applicationContext
        prefs = app.getSharedPreferences("soundbeam", Context.MODE_PRIVATE)
        readSettings()
        keys = VolumeKeys(app, prefs)
        speakers = SpeakerEngine(
            SpeakerStore(prefs),
            EngineParts(
                askForSound = { main.post { asker?.invoke() ?: speakers.soundRefused("Open SoundBeam to play on a speaker.") } },
                endSound = { CaptureService.end() },
                search = { found -> Discovery.search(app, found) },
                quiet = keys::hold,
                showVolume = keys::show,
                pauser = MusicPauser(app),
                session = { NetworkSession(app, this, it, scope) },
            ),
            scope,
        )
        extras = Extras(speakers) { app.getExternalFilesDir(Environment.DIRECTORY_MUSIC) ?: app.filesDir }
        home = Home(speakers, PhoneVolume(app), { Devices.hub }, scope)
        speakers.changed = { extras.check(); home.redraw(); Devices.hub?.speakersChanged() }
        StatusNote.follow(app, home, scope)
    }

    /** What this phone's sound could come out of now: changes when headphones come or go. */
    fun outputs(): String = app.getSystemService(android.media.AudioManager::class.java).getDevices(android.media.AudioManager.GET_DEVICES_OUTPUTS).joinToString { "${it.type}:${it.id}" }

    /** Off the main thread. */
    fun later(what: () -> Unit) { scope.launch { what() } }

    // ------------------------------------------------------------------------------ settings

    val eqGains = MutableStateFlow(List(10) { 0f })
    /** How far ahead AirPlay speakers are fed: shorter answers faster, longer survives weak Wi-Fi. */
    val airplayLatencyMs = MutableStateFlow(DEFAULT_AIRPLAY_LATENCY)
    const val DEFAULT_AIRPLAY_LATENCY = 500
    /** Playing on a speaker another of your devices uses takes a second tap. */
    val askBeforeMoving = MutableStateFlow(false)
    /** This phone makes no sound at all while a speaker plays. Off: next to none, for apps that pause on a silent phone (see [VolumeKeys]). */
    val fullySilent = MutableStateFlow(true)
    val captureExplained = MutableStateFlow(true)

    /** This phone's name: the one set in SoundBeam, else the phone's own. */
    var phoneName: String = Build.MODEL
        internal set
    private var systemName: String = Build.MODEL

    private fun readSettings() {
        // 0.4.x stored 700 ms as its default; those move to the newer, quicker one
        airplayLatencyMs.value = prefs.getInt("airplayLatencyMs", DEFAULT_AIRPLAY_LATENCY).let { if (it == 700) DEFAULT_AIRPLAY_LATENCY else it }
        systemName = runCatching { Settings.Global.getString(app.contentResolver, "device_name") }.getOrNull()?.takeIf { it.isNotBlank() } ?: Build.MODEL
        phoneName = prefs.getString("phoneName", null)?.takeIf { it.isNotBlank() } ?: systemName
        askBeforeMoving.value = prefs.getBoolean("askBeforeMoving", false)
        fullySilent.value = prefs.getBoolean("fullySilent", true)
        captureExplained.value = prefs.getBoolean("captureExplained", false)
        prefs.getString("eq", null)?.split(",")?.mapNotNull { it.toFloatOrNull() }?.takeIf { it.size == 10 }?.let { eqGains.value = it; equalizer.setGains(it) }
    }

    /** Blank: back to the phone's own name. */
    fun setPhoneName(name: String) {
        val n = name.trim()
        phoneName = n.ifEmpty { systemName }
        prefs.edit().apply { if (n.isEmpty()) remove("phoneName") else putString("phoneName", n) }.apply()
        Devices.hub?.nameChanged()
    }

    private fun set(f: MutableStateFlow<Boolean>, key: String, on: Boolean) {
        f.value = on
        if (ready) prefs.edit().putBoolean(key, on).apply()
    }

    fun setAskBeforeMoving(on: Boolean) = set(askBeforeMoving, "askBeforeMoving", on)
    fun setFullySilent(on: Boolean) { set(fullySilent, "fullySilent", on); keys.settle() }
    fun markCaptureExplained() = set(captureExplained, "captureExplained", true)

    fun setAirplayLatency(ms: Int) {
        airplayLatencyMs.value = ms
        prefs.edit().putInt("airplayLatencyMs", ms).apply()
    }

    fun setEq(gains: List<Float>) {
        eqGains.value = gains
        equalizer.setGains(gains)
        if (ready) prefs.edit().putString("eq", gains.joinToString(",")).apply()
    }

    // ------------------------------------------------------------------------------ what's playing

    val nowPlaying = MutableStateFlow<NowPlaying?>(null)
    val notificationAccess = MutableStateFlow(false)
    @Volatile var mediaController: MediaController? = null

    override val song: NowPlaying? get() = nowPlaying.value
    override val airPlayBufferMs: Int get() = airplayLatencyMs.value
    /** The id every AirPlay session carries (its DACP-ID): under this name a speaker looks for this phone when its buttons are pressed. */
    override val airPlayId: String get() = airplayIdentity().pairingId
    override fun media(command: String) = mediaCommand(command)

    /** Tells the app that plays: from a speaker's buttons, or this app's own. */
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

    // ------------------------------------------------------------------------------ AirPlay: who this phone is, and codes shown on a TV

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

    fun airplayDeviceIdColon(): String = airplayIdentity().pairingId.takeLast(12).chunked(2).joinToString(":")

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

    val pinRequest = MutableStateFlow<Device?>(null)
    private var pinAnswer: CompletableDeferred<String?>? = null

    /** Waits (on a background thread) until the user has typed the code the speaker shows. */
    fun awaitPin(device: Device): String? {
        val d = CompletableDeferred<String?>()
        synchronized(this) {
            pinAnswer?.complete(null)
            pinAnswer = d
        }
        pinRequest.value = device
        return runBlocking { withTimeoutOrNull(180_000) { d.await() } }.also { if (pinRequest.value?.id == device.id) pinRequest.value = null }
    }

    fun submitPin(pin: String?) {
        pinRequest.value = null
        synchronized(this) {
            pinAnswer?.complete(pin?.trim()?.takeIf { it.isNotEmpty() })
            pinAnswer = null
        }
    }
}
