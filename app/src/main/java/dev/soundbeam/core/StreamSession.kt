package dev.soundbeam.core

import android.content.Context
import android.os.Environment
import android.os.SystemClock
import dev.soundbeam.Engine
import dev.soundbeam.MusicPauser
import dev.soundbeam.airplay.AirPlayMaster
import dev.soundbeam.airplay.AirPlayOutput
import dev.soundbeam.airplay.PairingException
import dev.soundbeam.audio.AacEncoder
import dev.soundbeam.audio.WavFileSink
import dev.soundbeam.net.HttpStreamServer
import dev.soundbeam.net.LanWatcher
import dev.soundbeam.net.localIpAddress
import dev.soundbeam.outputs.AriaCastOutput
import dev.soundbeam.outputs.CastOutput
import dev.soundbeam.outputs.DlnaOutput
import dev.soundbeam.outputs.HeosOutput
import dev.soundbeam.outputs.LiveOutput
import dev.soundbeam.outputs.SonosOutput
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeoutOrNull
import java.io.File
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap

/**
 * Everything that exists while streaming: the HTTP server, AAC encoder, AirPlay timeline,
 * file recorder and the set of active outputs. Outputs can be added and removed at any time.
 *
 * Speakers that drop out (Wi-Fi lost, out of range, restarted) are reconnected by themselves,
 * following [ReconnectRules]: while every speaker is gone the music is paused, and if they are
 * not back within five minutes [onGiveUp] ends streaming.
 */
class StreamSession(private val ctx: Context, private val onGiveUp: () -> Unit = {}) : StreamEnv {

    /** This phone's address on the speakers' network; refreshed when Wi-Fi comes back. */
    @Volatile private var ip: String = localIpAddress(ctx) ?: "127.0.0.1"
    override val localIp: String get() = ip
    override var httpPort: Int = 0
        private set
    override val airplay = AirPlayMaster { Engine.airplayLatencyMs.value }

    private val http = HttpStreamServer(
        delayForHost = { Engine.delayForHost(it) },
        icyTitle = { Engine.nowPlaying.value?.displayTitle?.ifEmpty { null } ?: "SoundBeam" },
        artwork = { Engine.nowPlaying.value?.artworkJpeg },
    )
    private var aac: AacEncoder? = null
    private var file: WavFileSink? = null
    private val jobs = ArrayList<Job>()

    /** Outputs that get audio: playing, or connecting for the first time. */
    private val outputs = ConcurrentHashMap<String, Output>()
    /** When each output started playing (a drop soon after connecting is an error, not a drop-out). */
    private val upSince = ConcurrentHashMap<String, Long>()
    /** Speakers that dropped out and are being reconnected. */
    private val down = ConcurrentHashMap<String, Down>()
    private val hold = MusicHold()
    private val pauser = MusicPauser(ctx)
    private val lan = LanWatcher(ctx, onLost = { lanLost(it) }, onBack = { Engine.scope.launch { lanBack() } })
    @Volatile private var stopped = false
    private var lastRescan = 0L

    private class Down(var device: Device, val since: Long, val reason: String, val network: Boolean) {
        var attempts = 0
        var nextAt = 0L
        @Volatile var attempt: Output? = null
    }

    fun start() {
        httpPort = http.start()
        airplay.start()
        aac = runCatching { AacEncoder { http.writeAac(it) } }.getOrNull()
        if (Engine.saveEnabled.value) {
            val dir = ctx.getExternalFilesDir(Environment.DIRECTORY_MUSIC) ?: ctx.filesDir
            dir.mkdirs()
            val stamp = SimpleDateFormat("yyyyMMdd-HHmmss", Locale.US).format(Date())
            file = WavFileSink(File(dir, "soundbeam-$stamp.wav")).also {
                Engine.status.value = "Recording to ${it.file.absolutePath}"
            }
        }
        publishUrls()

        val selected = Engine.selected.value
        Engine.devices.value.filter { it.id in selected }.forEach { addOutput(it) }
        lan.start()

        // Push track changes to every output; refresh AirPlay progress periodically.
        jobs += Engine.scope.launch {
            Engine.nowPlaying.collect { np ->
                if (np != null) outputs.values.forEach { o -> runCatching { o.onMetadata(np) } }
            }
        }
        jobs += Engine.scope.launch {
            while (true) {
                delay(10_000)
                Engine.nowPlaying.value?.let { np -> outputs.values.forEach { o -> runCatching { o.onMetadata(np) } } }
            }
        }
        // Reconnect dropped speakers and look after the music while they are gone
        jobs += Engine.scope.launch {
            while (isActive) {
                delay(500)
                tick()
            }
        }
    }

    private fun publishUrls() {
        Engine.streamUrls.value = if (Engine.httpEnabled.value) listOf(wavUrl, aacUrl) else emptyList()
    }

    override fun artworkUrl(): String? {
        val art = Engine.nowPlaying.value?.artworkJpeg ?: return null
        return "http://$localIp:$httpPort/artwork.jpg?v=${art.size}"
    }

    fun output(id: String): Output? = outputs[id]

    /** Speakers in this session, including ones that are reconnecting. */
    fun activeDevices(): List<Device> = outputs.values.map { it.device } + down.values.map { it.device }

    private fun createOutput(d: Device, interactive: Boolean): Output? = try {
        when (d.protocol) {
            Protocol.AIRPLAY, Protocol.AIRPLAY2 -> AirPlayOutput(d, interactive)
            Protocol.CAST -> CastOutput(d)
            Protocol.SONOS -> SonosOutput(d)
            Protocol.HEOS -> HeosOutput(d)
            Protocol.DLNA -> DlnaOutput(d)
            Protocol.RECEIVER -> if (d.txt["live"] == "1") LiveOutput(d) else AriaCastOutput(d)
            Protocol.ARIACAST -> AriaCastOutput(d)
            Protocol.LIVE -> LiveOutput(d)
        }
    } catch (e: Exception) {
        Engine.setOutputState(d.id, OutputState.Failed(e.message ?: "unsupported"))
        null
    }

    fun addOutput(d: Device) {
        val o: Output
        synchronized(this) {
            if (stopped || outputs.containsKey(d.id) || down.containsKey(d.id)) return
            o = createOutput(d, interactive = true) ?: return
            outputs[d.id] = o
        }
        Engine.setOutputState(d.id, OutputState.Connecting)
        Engine.scope.launch {
            try {
                o.setVolume(Engine.volumeFor(d.id))
                o.setDelayMs(Engine.delayFor(d.id))
                o.start(this@StreamSession)
                val current = synchronized(this@StreamSession) {
                    (outputs[d.id] === o).also { mine ->
                        if (mine && Engine.outputStates.value[d.id] !is OutputState.Failed) {
                            upSince[d.id] = SystemClock.elapsedRealtime()
                            Engine.setOutputState(d.id, OutputState.Playing)
                        }
                    }
                }
                if (!current) {
                    // Dropped out while connecting (a fresh connection takes over), or switched off
                    if (down.containsKey(d.id)) runCatching { o.abandon() } else runCatching { o.stop() }
                }
            } catch (e: Exception) {
                if (outputs.remove(d.id, o)) {
                    Engine.setOutputState(d.id, OutputState.Failed(e.message ?: e.javaClass.simpleName))
                    runCatching { o.stop() }
                } else {
                    runCatching { o.abandon() }
                }
            }
        }
    }

    fun removeOutput(id: String) {
        val o: Output?
        synchronized(this) {
            down.remove(id)?.attempt?.let { a -> Engine.scope.launch { runCatching { a.abandon() } } }
            upSince.remove(id)
            o = outputs.remove(id)
        }
        Engine.setOutputState(id, null)
        if (o != null) Engine.scope.launch { runCatching { o.stop() } }
        Engine.scope.launch { tick() }
    }

    /** Called on the capture thread for every block of equalised PCM. */
    fun onPcm(pcm: ShortArray, len: Int, bytes: ByteArray) {
        if (dev.soundbeam.sync.AutoSync.inject(pcm, len)) {
            // test signal replaced the music: refresh the little-endian byte copy
            java.nio.ByteBuffer.wrap(bytes).order(java.nio.ByteOrder.LITTLE_ENDIAN).asShortBuffer().put(pcm, 0, len)
        }
        val byteLen = len * 2
        http.writeWav(bytes, byteLen)
        aac?.let { runCatching { it.encode(bytes, byteLen) } }
        airplay.write(pcm, len)
        for (o in outputs.values) o.onPcm(pcm, len)
        file?.let { runCatching { it.write(bytes, byteLen) } }
    }

    // ------------------------------------------------------------------------------ drop-outs

    /** An output noticed its speaker stopped answering. */
    override fun lost(output: Output, reason: String) {
        val offline = !reachable(output.device.host)
        markDown(output, if (offline) WIFI_LOST else reason, network = offline)
    }

    /** Wi-Fi went away (or the phone's address on it changed): every speaker there is unreachable. */
    internal fun lanLost(gone: List<Subnet>) { // internal: driven directly by the tests
        outputs.values.filter { o -> gone.any { it.contains(o.device.host) } }
            .forEach { markDown(it, WIFI_LOST, network = true) }
    }

    /** Wi-Fi is usable again: reconnect everything now instead of waiting for the next retry. */
    internal fun lanBack() {
        if (stopped) return
        localIpAddress(ctx)?.let { ip = it }
        publishUrls()
        val now = SystemClock.elapsedRealtime()
        synchronized(this) {
            down.values.forEach { d ->
                d.attempts = 0
                d.nextAt = now
            }
        }
        // A restarted router may have given the speakers new addresses
        if (down.isNotEmpty() && now - lastRescan > 30_000) {
            lastRescan = now
            Engine.scan(ctx)
        }
        Engine.scope.launch { tick() }
    }

    private fun markDown(o: Output, reason: String, network: Boolean) {
        val id = o.device.id
        synchronized(this) {
            if (stopped || !outputs.remove(id, o)) return
            val now = SystemClock.elapsedRealtime()
            val since = upSince.remove(id)
            Engine.scope.launch { runCatching { o.abandon() } }
            val stable = since != null && now - since >= ReconnectRules.STABLE_MS
            if (!stable && !network) {
                // Dropped straight after connecting: a real problem, not a drop-out
                Engine.setOutputState(id, OutputState.Failed(reason))
                return
            }
            down[id] = Down(o.device, now, reason, network).also {
                it.nextAt = now + if (network) WAIT_FOR_NETWORK_MS else ReconnectRules.retryDelay(0)
            }
            Engine.setOutputState(id, OutputState.Reconnecting(reason))
        }
        Engine.scope.launch { tick() }
    }

    /** Runs every half second and after every change. */
    private fun tick() {
        if (stopped) return
        val now = SystemClock.elapsedRealtime()
        // One at a time, so pause and resume can never be carried out in the wrong order
        synchronized(this) {
            if (stopped) return
            for (d in down.values.toList()) {
                if (d.attempt != null) continue
                if (outputs.isNotEmpty() && now - d.since >= ReconnectRules.GIVE_UP_MS) {
                    // The other speakers still play: let this one go, as an iPhone does
                    down.remove(d.device.id)
                    Engine.setOutputState(d.device.id, OutputState.Failed("out of reach for 5 minutes"))
                    continue
                }
                if (now >= d.nextAt) attempt(d, now)
            }
            val wifi = down.values.any { it.network }
            when (hold.update(now, outputs.size + down.size, down.size)) {
                MusicHold.Action.PAUSE -> {
                    pauser.pause()
                    Engine.status.value = if (wifi) {
                        "Wi-Fi lost. Your music is paused until your speakers are back."
                    } else {
                        "Your speakers stopped answering. Your music is paused until they're back."
                    }
                }
                MusicHold.Action.RESUME -> {
                    pauser.resume()
                    Engine.status.value = "Reconnected. Your music carries on."
                }
                MusicHold.Action.KEEP_PAUSED -> pauser.keepPaused()
                MusicHold.Action.BACK -> Engine.status.value = "Your speakers are back. Press play to continue."
                MusicHold.Action.STOP -> {
                    pauser.keepPaused()
                    Engine.status.value = "SoundBeam stopped: your speakers were out of reach for 5 minutes"
                    onGiveUp() // posts to the service; must not stop the session from inside this lock
                }
                MusicHold.Action.NONE -> {}
            }
        }
    }

    /** Starts one reconnect attempt (called with the lock held). */
    private fun attempt(d: Down, now: Long) {
        // A rescan may have found the speaker at a new address
        val dev = Engine.devices.value.firstOrNull { it.id == d.device.id } ?: d.device
        if (!reachable(dev.host)) {
            // No Wi-Fi to reach it on: try again later, and never send audio over mobile data
            d.nextAt = now + WAIT_FOR_NETWORK_MS
            return
        }
        val o = createOutput(dev, interactive = false) ?: run { down.remove(dev.id); return }
        d.device = dev
        d.attempt = o
        d.attempts++
        Engine.scope.launch { finishAttempt(d, o) }
    }

    private fun finishAttempt(d: Down, o: Output) {
        val id = d.device.id
        val error = try {
            o.setVolume(Engine.volumeFor(id))
            o.setDelayMs(Engine.delayFor(id))
            o.start(this)
            null
        } catch (e: Exception) {
            e
        }
        var unwanted = false
        synchronized(this) {
            d.attempt = null
            when {
                stopped || down[id] !== d -> unwanted = true
                error == null -> {
                    down.remove(id)
                    outputs[id] = o
                    upSince[id] = SystemClock.elapsedRealtime()
                    Engine.setOutputState(id, OutputState.Playing)
                }
                error is PairingException && error.needsPin -> {
                    down.remove(id)
                    Engine.setOutputState(id, OutputState.Failed("needs pairing again: switch it off and on to enter the code"))
                }
                else -> d.nextAt = SystemClock.elapsedRealtime() + ReconnectRules.retryDelay(d.attempts - 1)
            }
        }
        if (error != null) {
            runCatching { o.abandon() }
        } else if (unwanted) {
            runCatching { o.stop() } // switched off (or streaming stopped) while reconnecting
        }
        tick()
    }

    /** True if the phone has a direct network path to [host] right now (unknown hosts: assume yes). */
    private fun reachable(host: String): Boolean {
        if (ReconnectRules.ipv4(host) == null) return true
        return LanWatcher.localSubnets().any { it.contains(host) }
    }

    fun stop() {
        val pending: List<Output>
        synchronized(this) {
            stopped = true
            pending = down.values.mapNotNull { it.attempt }
            down.clear()
        }
        lan.stop()
        jobs.forEach { it.cancel() }
        pending.forEach { runCatching { it.abandon() } }
        // Streaming ended while the music was held for missing speakers: leave it paused
        pauser.keepPaused()
        val all = outputs.values.toList()
        outputs.clear()
        upSince.clear()
        // Give receivers a moment to receive TEARDOWN/Stop before the process may be frozen.
        runBlocking {
            withTimeoutOrNull(3000) {
                all.map { o -> Engine.scope.launch { runCatching { o.stop() } } }.forEach { it.join() }
            }
        }
        all.forEach { Engine.setOutputState(it.device.id, null) }
        Engine.outputStates.value = emptyMap()
        http.stop()
        airplay.stop()
        aac?.release()
        file?.let { runCatching { it.stop() } }
        Engine.streamUrls.value = emptyList()
    }

    companion object {
        const val WIFI_LOST = "Wi-Fi lost"

        /** Slow check while there is no Wi-Fi; the network watcher normally reconnects sooner. */
        private const val WAIT_FOR_NETWORK_MS = 15_000L
    }
}
