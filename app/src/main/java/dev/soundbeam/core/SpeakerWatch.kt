package dev.soundbeam.core

import android.os.SystemClock
import android.util.Log
import dev.soundbeam.Engine
import dev.soundbeam.net.CastClient
import dev.soundbeam.net.HeosClient
import dev.soundbeam.net.Upnp
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentHashMap

/** What a speaker this phone isn't playing on does: its volume (0 while muted) and what it plays for someone else. */
data class SpeakerStatus(val volume: Int?, val doing: String?)

/**
 * The speakers this phone isn't playing on, while the list of them is on screen: the volume each one has, what it says it
 * plays, and a way to change its volume, whoever it plays for. Through the speaker's own controls (Chromecast, Sonos and
 * other UPnP, HEOS), which need no AirPlay session, so nothing that plays there is interrupted. Chromecasts tell about
 * every change; the others are asked every 3 seconds.
 */
object SpeakerWatch {
    /** By speaker ([SpeakerGroup.key]). */
    val status = MutableStateFlow<Map<String, SpeakerStatus>>(emptyMap())

    private class Watched(val group: SpeakerGroup) {
        var job: Job? = null
        @Volatile var cast: CastClient? = null
        @Volatile var sentAt = 0L
        @Volatile var pending: Int? = null
        @Volatile var sending = false
    }

    private val watched = ConcurrentHashMap<String, Watched>()

    /** For pictures of made-up speakers: nothing is asked. */
    @Volatile internal var pretend = false

    /** Watches these speakers (none: the list left the screen). Those that stay aren't interrupted. */
    @Synchronized
    fun watch(groups: List<SpeakerGroup>) {
        if (pretend) return
        val wanted = groups.filter { controlOf(it) != null }.associateBy { it.key }
        for ((key, w) in watched.entries.toList()) {
            val g = wanted[key]
            if (g != null && addresses(g) == addresses(w.group)) continue
            watched.remove(key)
            w.job?.cancel()
            runCatching { w.cast?.close() }
            status.update { it - key }
        }
        for ((key, g) in wanted) {
            if (watched.containsKey(key)) continue
            val w = Watched(g)
            watched[key] = w
            w.job = Engine.scope.launch {
                while (isActive) {
                    val ok = runCatching { if (controlOf(g) == Protocol.CAST) followCast(w) else show(w, ask(g)) }
                    if (ok.isFailure) show(w, SpeakerStatus(null, null), force = true) // it doesn't answer: no volume to show
                    delay(3_000)
                }
            }
        }
    }

    private fun addresses(g: SpeakerGroup) = g.options.map { "${it.id}@${it.host}:${it.port}" }

    /** How a speaker can be controlled without playing on it; null when it can't (AirPlay alone). */
    private fun controlOf(g: SpeakerGroup): Protocol? = when {
        g.options.any { it.protocol == Protocol.CAST } -> Protocol.CAST
        g.options.any { it.renderer?.renderingControlUrl != null } -> Protocol.DLNA
        g.options.any { it.protocol == Protocol.HEOS && it.txt["pid"]?.toLongOrNull() != null } -> Protocol.HEOS
        else -> null
    }

    private fun renderer(g: SpeakerGroup) = g.options.firstNotNullOf { it.renderer?.takeIf { r -> r.renderingControlUrl != null } }

    private fun ask(g: SpeakerGroup): SpeakerStatus {
        if (controlOf(g) == Protocol.DLNA) {
            val r = renderer(g)
            return SpeakerStatus(Upnp.getVolume(r), Upnp.nowPlaying(r))
        }
        val d = g.options.first { it.protocol == Protocol.HEOS }
        return HeosClient(d.host).use { c -> c.connect(); SpeakerStatus(c.getVolume(d.txt.getValue("pid").toLong()), null) }
    }

    private suspend fun followCast(w: Watched) {
        val d = w.group.options.first { it.protocol == Protocol.CAST }
        val c = CastClient(d.host, d.port)
        var closed = false
        c.onClosed = { _, _ -> closed = true }
        c.onVolume = { v -> show(w, SpeakerStatus(v, c.doing)) }
        try {
            c.connect()
            w.cast = c
            if (c.getStatus(5_000) == null) return
            while (!closed) {
                show(w, SpeakerStatus(c.volume, c.doing))
                delay(2_000)
            }
        } finally {
            w.cast = null
            c.close() // never stop(): what plays there belongs to someone else
        }
    }

    private fun show(w: Watched, s: SpeakerStatus, force: Boolean = false) {
        val key = w.group.key
        if (watched[key] !== w) return
        // The answer may still be the volume before the one just sent
        val mine = w.pending != null || SystemClock.elapsedRealtime() - w.sentAt < 1_500
        status.update { m -> m + (key to if (mine && !force) s.copy(volume = m[key]?.volume ?: s.volume) else s) }
    }

    /** Changes a speaker's volume; false if there's no way to (then a device playing on it has to). */
    fun setVolume(key: String, volume: Int): Boolean {
        val w = watched[key] ?: return false
        if (status.value[key]?.volume == null) return false
        val v = volume.coerceIn(0, 100)
        w.pending = v
        w.sentAt = SystemClock.elapsedRealtime()
        status.update { m -> m + (key to (m[key] ?: SpeakerStatus(v, null)).copy(volume = v)) }
        synchronized(w) {
            if (w.sending) return true
            w.sending = true
        }
        Engine.scope.launch {
            while (true) {
                val next = synchronized(w) {
                    w.pending.also {
                        w.pending = null
                        if (it == null) w.sending = false
                    }
                } ?: break
                runCatching { send(w, next) }.onFailure { Log.i("SoundBeam", "${w.group.name}: volume: ${it.message}") }
                w.sentAt = SystemClock.elapsedRealtime()
                delay(30)
            }
        }
        return true
    }

    private fun send(w: Watched, v: Int) {
        when (controlOf(w.group)) {
            Protocol.CAST -> (w.cast ?: throw java.io.IOException("not connected to the Chromecast")).setVolume(v)
            Protocol.DLNA -> Upnp.setVolumeAndUnmute(renderer(w.group), v)
            Protocol.HEOS -> {
                val d = w.group.options.first { it.protocol == Protocol.HEOS }
                HeosClient(d.host).use { c -> c.connect(); c.setVolume(d.txt.getValue("pid").toLong(), v) }
            }
            else -> {}
        }
    }
}
