package dev.soundbeam.core

import android.os.SystemClock
import android.util.Log
import dev.soundbeam.airplay.AirPlayOutput
import dev.soundbeam.airplay.PairingException
import dev.soundbeam.airplay.RemoteAction
import dev.soundbeam.handoff.SpeakersOfThisPhone
import dev.soundbeam.net.LanWatcher
import dev.soundbeam.net.Renderer
import dev.soundbeam.net.Upnp
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull
import kotlin.math.roundToInt

enum class SpeakerState { OFF, CONNECTING, PLAYING, RECONNECTING, NEEDS_PIN }

/**
 * One speaker as the list shows it. A finished picture: nothing in it changes later.
 * @param on chosen here: it plays from this phone, or is about to
 */
data class SpeakerView(
    val id: String, val name: String, val on: Boolean, val state: SpeakerState, val problem: String?, val volume: Int, val hasVolume: Boolean,
    val isTv: Boolean, val isPhone: Boolean,
    /** One of your other devices plays on it. */
    val peerName: String? = null,
    /** What it plays for someone else ("Song - Artist", "YouTube"). */
    val doing: String? = null,
    /** The ids it has on every device, to tell that another device's speaker is the same one. */
    val ids: List<String> = emptyList(),
    val kind: String = "", val viaId: String = "", val ways: List<Pair<String, String>> = emptyList(), val delayMs: Int = 0,
)

/** Pauses what plays on this phone, and lets it carry on. */
interface Pauser {
    fun pause()
    fun resume()
    /** Lets go without restarting the music. */
    fun keepPaused()
    /** Pauses without meaning to carry on. Returns when it's paused. */
    suspend fun pauseForGood()
}

/** What the engine takes from Android and the network. The tests hand in their own. */
class EngineParts(
    /** Needs this phone's sound (Android asks the user): ends in [SpeakerEngine.soundReady] or [SpeakerEngine.soundRefused]. */
    val askForSound: () -> Unit,
    /** Nobody listens to this phone's sound any more. */
    val endSound: () -> Unit,
    /** Looks for speakers for a few seconds, telling of each as it answers. Blocks. */
    val search: (found: (List<Device>) -> Unit) -> Unit,
    val answers: (Device, Int) -> Boolean = SpeakerMemory::answers,
    /** The speakers can be heard: this phone is silent, and its volume keys move them. */
    val quiet: (Boolean) -> Unit,
    val showVolume: (Int) -> Unit = {},
    val pauser: Pauser,
    /** The networks this phone is on. */
    val subnets: () -> List<Subnet> = LanWatcher::localSubnets,
    val session: (SpeakerEngine) -> NetworkSession,
)

/**
 * Plays this phone's sound on network speakers: AirPlay 1 and 2, Chromecast, Sonos, HEOS, DLNA, AriaCast and SoundBeam Live /
 * Receiver, several at once. The same rules as SpeakerEngine.cs on Windows.
 *
 * Choosing a speaker is all it takes: it connects, and when it can be heard this phone (or the speaker before it) goes quiet.
 * One that drops out is reconnected; when every speaker is gone the music is paused, and carries on if they're back within
 * 30 s; one that stays away 5 minutes is let go. Nothing here runs while nothing plays. Every method returns at once.
 */
class SpeakerEngine(private val store: SpeakerStore, private val parts: EngineParts, private val scope: CoroutineScope) : SpeakersOfThisPhone {
    /** Held only for a moment, never while anything waits for a speaker or the network. */
    private val gate = Any()
    private val memory = SpeakerMemory(store.known, store::moved)
    private var searching: Job? = null
    private var lastSearch = NEVER
    private var lastRescan = NEVER

    /** The speakers chosen now (id, name). */
    private val chosen = LinkedHashMap<String, String>()
    /** Chosen, but not connecting yet: another device lets go of it first, or this phone's sound isn't there yet. */
    private val coming = HashSet<String>()
    /** Speakers that play on until the one that replaces them can be heard (old id, new id). */
    private val leaving = HashMap<String, String>()
    /** The last speaker went to another device: this phone stays silent until its music has paused, or that would start up here. */
    private var pausing = false
    /** Why a speaker didn't play, shown next to it for a while. */
    private val problems = HashMap<String, Pair<String, Double>>()
    private val live = LinkedHashMap<String, Speaker>()
    private var session: NetworkSession? = null
    private var ticker: Job? = null
    private var hold = MusicHold()
    private val together = VolumeGroup()
    private val beforeMute = HashMap<String, Int>()
    private val asked = HashMap<String, Pair<Int, Double>>()
    private var order: Map<String, Long> = emptyMap()
    private var watching = false

    private class Speaker(val id: String, var device: Device) {
        var output: Output? = null
        var state = SpeakerState.CONNECTING
        var problem: String? = null
        var upSince = Double.NaN
        var downSince = Double.NaN
        var nextAt = 0.0
        var network = false
        var attempting = false
        var attempts = 0
        /** From then on it can be heard: it plays, and its buffer has filled. */
        var audibleAt = Double.POSITIVE_INFINITY
        /** The volume was changed here while the speaker was away: it gets that one when it's back. */
        var volumeChosen = false
        /** What an AirPlay session of this phone looks like to the speaker, to tell it from someone else's later. */
        var ourUri: String? = null
        val isPhone get() = device.protocol == Protocol.LIVE
    }

    /** Something changed: the list, a speaker's state, the notice. Called from any thread. */
    @Volatile var changed: () -> Unit = {}
    @Volatile var peers: SpeakerPeers? = null
    /** A sentence about what just happened (a drop-out, a stop), or null. */
    @Volatile var notice: String? = null
    /** Also needs this phone's sound: a recording, a browser that listens. */
    @Volatile var others: () -> Boolean = { false }
    /** Gets the sound too (bytes, how many), on the capture thread. */
    @Volatile var tap: ((ByteArray, Int) -> Unit)? = null
    /** Android was asked for this phone's sound, and the answer isn't there yet. */
    @Volatile var asking = false
        private set

    val playing: Boolean get() = synchronized(gate) { session != null || chosen.isNotEmpty() }
    val isSearching get() = searching?.isActive == true
    /** The speakers can be heard, or are being waited for. */
    override val soundOnSpeakers: Boolean get() = synchronized(gate) { session != null && live.values.any { !it.isPhone } }

    private fun raise() {
        updateWatches()
        changed()
    }

    // ------------------------------------------------------------------------------ the list

    /** The speakers here, the ones used lately first. The order stays the same while the list is open. */
    fun list(): List<SpeakerView> = synchronized(gate) {
        val here = memory.here
        (here.map { view(it.key, it.name, it) } + chosen.filter { c -> here.none { it.key == c.key } }.map { view(it.key, it.value, null) })
            .sortedWith(compareByDescending<SpeakerView> { order[it.id] ?: 0L }.thenBy { it.name.lowercase() })
    }

    private fun group(id: String) = memory.here.firstOrNull { it.key == id }

    private fun view(id: String, name: String, g: SpeakerGroup?): SpeakerView {
        val x = live[id]
        val on = id in chosen && id !in leaving
        val dev = x?.device ?: g?.choose(store.via[id])
        var state = if (!on) SpeakerState.OFF else x?.state ?: SpeakerState.CONNECTING
        if (state == SpeakerState.PLAYING && now < x!!.audibleAt) state = SpeakerState.CONNECTING // its buffer still fills
        val problem = if (on) x?.problem else problems[id]?.takeIf { now - it.second < 60 }?.first
        val ids = idsOf(id)
        val peer = if (x == null && ids.isNotEmpty()) peers?.playingOn(ids) else null
        val status = if (x == null) SpeakerWatch.status.value[id] else null
        var elsewhere = if (x == null) status?.volume ?: peer?.volume else null
        if (x == null && status?.volume == null) asked[id]?.let { (v, at) -> if (now - at < 4) elsewhere = v else asked.remove(id) }
        return SpeakerView(id, name, on, state, problem, elsewhere ?: volumeFor(id), on || elsewhere != null, g?.kind == SpeakerKind.TV, dev?.protocol == Protocol.LIVE,
            peer?.peerName, status?.doing?.ifEmpty { null }, ids, dev?.let { kindOf(it, x?.output) } ?: "", dev?.id ?: "",
            g?.options?.map { it.id to kindOf(it, null) } ?: emptyList(), delayFor(id))
    }

    /** "AirPlay" for an AirPlay 2 speaker that plays over AirPlay 1 (a Sonos, or one that needed the fallback). */
    private fun kindOf(d: Device, o: Output?) = Speakers.connectionTitle(
        if (d.protocol == Protocol.AIRPLAY2 && (if (o is AirPlayOutput) !o.isAirPlay2 else needsAirPlay1(d) || AirPlayOutput.prefersAirPlay1(d))) Protocol.AIRPLAY else d.protocol)

    internal fun needsAirPlay1(d: Device) = d.id in store.airPlay1
    internal fun noteAirPlay1(d: Device) { if (store.airPlay1.add(d.id)) store.save() }

    fun volumeFor(id: String): Int = synchronized(gate) { store.volumes[id] ?: if ((live[id]?.device ?: group(id)?.chosen)?.protocol == Protocol.LIVE) 100 else 50 }
    private fun delayFor(id: String) = store.delays[id] ?: 0

    /**
     * Looks for speakers. Those from before are asked directly and show within a moment; the rest as they answer the search.
     * Several calls at once share one search.
     */
    fun search(): Job = synchronized(gate) {
        searching?.takeIf { it.isActive } ?: scope.launch { searchNow(); lastSearch = now }.also { searching = it; it.invokeOnCompletion { raise() } }
    }.also { raise() }

    private suspend fun searchNow() {
        val found = HashSet<String>()
        fun here(d: List<Device>, asked: Boolean = false) {
            if (synchronized(gate) { found += d.map { it.id }; memory.found(d, asked) }) raise()
        }
        suspend fun knock(onList: Boolean, ms: Int) = synchronized(gate) { memory.unconfirmed(onList, found) }
            .map { d -> scope.launch { if (parts.answers(d, ms)) here(listOf(d), asked = true) } }.forEach { it.join() }
        try {
            val before = scope.launch { knock(false, 1_500) }
            parts.search { here(it) }
            before.join()
            knock(true, 1_000)
            synchronized(gate) { memory.searched(found) { it in live }; store.known = memory.toSave() }
            store.save()
        } catch (e: Exception) { Log.w(TAG, "speakers: search", e) }
    }

    /** Searches unless that was just done (the list opens). */
    fun searchIfOld(maxAge: Double = 20.0) { if (now - lastSearch > maxAge) search() }

    // ------------------------------------------------------------------------------ choosing speakers

    /** Plays there and nowhere else. What plays now goes on until the new speaker can be heard. */
    fun play(id: String) = choose(id, only = true)
    /** Plays there too. */
    fun add(id: String) = choose(id, only = false)
    /** Stops playing there. When it was the last speaker, the sound is back on this phone. */
    fun remove(id: String) {
        synchronized(gate) { drop(id) }
        after()
    }
    /** Back to this phone. */
    fun playHere() { stop() }

    private fun after() {
        stopIfIdle()
        updateQuiet()
        raise()
    }

    private fun choose(id: String, only: Boolean) {
        var there = false
        synchronized(gate) {
            notice = null
            problems.remove(id)
            leaving.remove(id) // tapped again on its way out
            there = id in chosen
            chosen[id] = group(id)?.name ?: chosen[id] ?: id
            if (only) for (other in chosen.keys.filter { it != id })
                // What can be heard goes on for now, the rest isn't wanted any more
                if (!heard(id) && heard(other)) leaving[other] = id else drop(other)
            if (!there) coming += id
        }
        raise()
        if (!there) scope.launch { bring(id) } else updateQuiet()
    }

    /** It plays, and its buffer has filled (lock held). */
    private fun heard(id: String) = live[id]?.let { (it.state == SpeakerState.PLAYING || it.state == SpeakerState.RECONNECTING) && now >= it.audibleAt } == true

    /** Not chosen any more: stops playing there (lock held). Done when the speaker is free again. */
    private fun drop(id: String): Deferred<Unit>? {
        chosen.remove(id)
        coming.remove(id)
        leaving.remove(id)
        // It was to replace others: they stay
        leaving.entries.removeAll { it.value == id }
        return if (live.remove(id) != null) session?.remove(id) else null
    }

    private suspend fun bring(id: String) {
        takeFromPeer(id)
        val ready = synchronized(gate) { if (id !in coming) return; session != null }
        if (ready) join(id) else needSound() // goes on in soundReady
    }

    /** Asks for this phone's sound, unless it's there or asked for already. */
    fun needSound() {
        synchronized(gate) {
            if (session != null || asking) return
            asking = true
        }
        parts.askForSound()
    }

    private fun join(id: String) {
        synchronized(gate) {
            val s = session ?: return
            if (!coming.remove(id)) return // changed their mind meanwhile
            val g = group(id)
            if (g == null) {
                problems[id] = "Couldn't play: it isn't on this network" to now
                drop(id)
            } else if (id !in live) {
                val x = Speaker(id, g.choose(store.via[id]))
                live[id] = x
                store.used[id] = System.currentTimeMillis()
                Log.i(TAG, "speakers: playing on ${g.name}")
                connect(s, x)
            }
        }
        store.save()
        after()
    }

    /** This phone's sound is there: the chosen speakers connect. */
    fun soundReady() {
        val ids = synchronized(gate) {
            asking = false
            if (session == null) {
                hold = MusicHold()
                session = parts.session(this).also { it.start() }
                ticker = scope.launch { while (true) { delay(500); tick() } }
            }
            coming.toList()
        }
        ids.forEach(::join)
        after()
    }

    /** The user didn't let SoundBeam hear this phone's sound. */
    fun soundRefused(why: String?) {
        synchronized(gate) {
            asking = false
            if (session != null) return
            chosen.keys.toList().forEach { drop(it) }
        }
        notice = why
        raise()
    }

    /** New sound (44.1 kHz stereo) for every speaker. Called on the capture thread. */
    fun write(pcm: ShortArray, len: Int, bytes: ByteArray) {
        session?.onPcm(pcm, len, bytes)
        tap?.invoke(bytes, len * 2)
    }
    /** Someone listens who needs every bit of sound at once (a friend's phone). */
    val hurry get() = session?.hurry == true
    fun currentSession() = session

    /** The replaced speakers go once the new one can be heard (lock held). */
    private fun letGoOfReplaced() {
        for ((old, by) in leaving.toList()) if (heard(by)) drop(old) else if (by !in chosen) leaving.remove(old)
    }

    fun setDelay(id: String, ms: Int) {
        val v = ms.coerceIn(0, 8000)
        synchronized(gate) {
            if (v == 0) store.delays.remove(id) else store.delays[id] = v
            live[id]?.output?.setDelayMs(v)
        }
        store.save()
        raise()
    }

    /** Connects a speaker another way (AirPlay 2, Sonos, DLNA…); reconnects it if it's playing. */
    fun setVia(id: String, deviceId: String) {
        synchronized(gate) {
            val g = group(id) ?: return
            if (g.options[0].id == deviceId) store.via.remove(id) else store.via[id] = deviceId
            val s = session
            if (s != null && live.remove(id) != null) {
                s.remove(id)
                live[id] = Speaker(id, g.choose(store.via[id])).also { connect(s, it) }
            }
        }
        store.save()
        updateQuiet()
        raise()
    }

    /** Ends playing when nothing is left that needs it. */
    fun stopIfIdle() {
        if (synchronized(gate) { session == null || chosen.isNotEmpty() } || others()) return
        stop(notice)
    }

    /** @return done when the speakers are free again */
    fun stop(why: String? = null): Job? {
        val s: NetworkSession?
        synchronized(gate) {
            notice = why
            chosen.clear(); coming.clear(); leaving.clear(); live.clear()
            pausing = false
            s = session
            session = null
            asking = false
            ticker?.cancel()
            // Streaming ended while the music was held for missing speakers: it stays paused
            if (s != null) parts.pauser.keepPaused()
            // At once, before anything new can start: a speaker is told to stop before it's told to play again
            s?.close()
        }
        updateQuiet()
        parts.endSound()
        raise()
        return s?.let { scope.launch { it.dispose() } }
    }

    private fun connect(s: NetworkSession, x: Speaker) {
        val o = s.add(x.id, x.device, volumeFor(x.id), delayFor(x.id), interactive = !x.attempting)
        x.output = o
        if (x.volumeChosen) o.changeVolume(volumeFor(x.id))
        x.volumeChosen = false
    }

    // ------------------------------------------------------------------------------ connect, drop out, come back

    private fun byOutput(o: Output) = live.values.firstOrNull { it.output === o }

    /** A speaker plays now. */
    internal fun onPlaying(o: Output) {
        synchronized(gate) {
            val x = byOutput(o) ?: return
            if (x.state != SpeakerState.PLAYING) {
                noteOurUri(x, o)
                if (x.audibleAt.isInfinite()) x.audibleAt = now + o.startsAfterMs / 1000.0
            }
            x.attempting = false
            x.attempts = 0
            x.state = SpeakerState.PLAYING
            x.problem = null
            x.upSince = now
            x.downSince = Double.NaN
        }
        updateQuiet(); raise(); tick()
    }

    internal fun onNeedsPin(o: Output, waiting: Boolean) {
        synchronized(gate) { byOutput(o)?.let { it.state = if (waiting) SpeakerState.NEEDS_PIN else SpeakerState.CONNECTING } }
        raise()
    }

    /** Stopped on the speaker, or taken over by another app: that's someone's choice, so no reconnecting. */
    internal fun onEnded(o: Output, why: String) {
        val name = synchronized(gate) {
            val x = byOutput(o) ?: return
            problems[x.id] = why to now
            nameFor(x.id).also { _ -> drop(x.id) }
        }
        afterEnded(name, why)
        updateQuiet(); raise()
    }

    /** It couldn't connect, or it plays and stopped answering. */
    internal fun onFailed(o: Output, error: Exception) {
        val why = error.message ?: error.javaClass.simpleName
        var dropped: Speaker? = null
        synchronized(gate) {
            val x = byOutput(o) ?: return
            when {
                x.attempting -> {
                    x.attempting = false
                    x.output = null
                    session?.remove(x.id, tell = false)
                    if (error is PairingException && error.needsPin) fail(x, "It needs pairing again. Choose it again to type its code.")
                    else x.nextAt = now + ReconnectRules.retryDelay(x.attempts - 1) / 1000.0
                }
                x.state == SpeakerState.PLAYING -> {
                    lost(x, why)
                    if (x.state == SpeakerState.RECONNECTING && !x.network) {
                        dropped = x
                        x.nextAt = now + 2.5 // after the check for a take-over
                    }
                }
                else -> fail(x, "Couldn't play: $why")
            }
        }
        dropped?.let(::checkTakenOver)
        after(); tick()
    }

    /** A playing speaker stopped answering (lock held). */
    private fun lost(x: Speaker, reason: String) {
        val offline = !reachable(x.device.host)
        val stable = !x.upSince.isNaN() && now - x.upSince >= ReconnectRules.STABLE_MS / 1000.0
        x.output = null
        session?.remove(x.id, tell = false)
        // Dropped straight after connecting: a real problem, not a drop-out
        if (!stable && !offline) return fail(x, "Couldn't play: $reason")
        x.state = SpeakerState.RECONNECTING
        x.problem = if (offline) "Wi-Fi lost" else reason
        x.network = offline
        x.downSince = now
        x.nextAt = now + if (offline) WAIT_FOR_NETWORK else 1.0
        Log.i(TAG, "speakers: lost ${x.device.name} (${x.problem}), reconnecting")
    }

    /**
     * It doesn't play and won't be tried again until it's chosen again (lock held). What it was to replace plays on; if nothing
     * else plays, the sound is still on this phone, because it only goes quiet for a speaker that plays.
     */
    private fun fail(x: Speaker, why: String) {
        Log.i(TAG, "speakers: ${nameFor(x.id)}: $why")
        problems[x.id] = why to now
        val name = nameFor(x.id)
        drop(x.id)
        if (chosen.isEmpty()) notice = "$name: $why"
    }

    /** Every half second while playing, and after every change: reconnects, and looks after the music. */
    private fun tick() {
        var stop: String? = null
        synchronized(gate) {
            if (session == null) return
            val anyUp = live.values.any { it.state == SpeakerState.PLAYING }
            for (x in live.values.toList()) {
                if (x.state != SpeakerState.RECONNECTING || x.attempting) continue
                // The other speakers still play: let this one go, as an iPhone does
                if (anyUp && now - x.downSince >= ReconnectRules.GIVE_UP_MS / 1000.0) fail(x, "Out of reach for 5 minutes")
                else if (now >= x.nextAt) attempt(x)
            }
            val up = live.values.count { it.state == SpeakerState.PLAYING }
            val down = live.values.count { it.state == SpeakerState.RECONNECTING }
            when (hold.update(SystemClock.elapsedRealtime(), up + down, down)) {
                MusicHold.Action.PAUSE -> {
                    parts.pauser.pause()
                    notice = if (live.values.any { it.state == SpeakerState.RECONNECTING && it.network }) "Wi-Fi lost. Your music is paused until your speakers are back."
                        else "Your speakers stopped answering. Your music is paused until they're back."
                }
                MusicHold.Action.RESUME -> { parts.pauser.resume(); notice = "Reconnected. Your music carries on." }
                MusicHold.Action.KEEP_PAUSED -> parts.pauser.keepPaused()
                MusicHold.Action.BACK -> notice = "Your speakers are back. Press play to continue."
                MusicHold.Action.STOP -> { parts.pauser.keepPaused(); stop = "SoundBeam stopped: your speakers were out of reach for 5 minutes" }
                MusicHold.Action.NONE -> {}
            }
        }
        stop?.let { stop(it) }
    }

    /** One reconnect attempt (lock held). */
    private fun attempt(x: Speaker) {
        // A rescan may have found the speaker at a new address
        val dev = group(x.id)?.options?.firstOrNull { it.id == x.device.id } ?: x.device
        if (!reachable(dev.host)) { x.nextAt = now + WAIT_FOR_NETWORK; return } // and never over mobile data
        x.device = dev
        x.attempting = true
        x.attempts++
        session?.let { connect(it, x) }
    }

    /** Wi-Fi was lost, came back, or is another one. */
    fun networkChanged() {
        var rescan = false
        synchronized(gate) {
            if (session == null) return
            session?.networkChanged()
            for (x in live.values.toList()) {
                val reach = reachable(x.device.host)
                if (!reach && (x.state == SpeakerState.PLAYING || x.state == SpeakerState.CONNECTING)) {
                    // Every speaker on the lost network is gone now, not when its connection times out
                    x.upSince = now - 60
                    lost(x, "Wi-Fi lost")
                } else if (reach && x.state == SpeakerState.RECONNECTING) {
                    x.attempts = 0
                    x.nextAt = now
                    rescan = true
                }
            }
            // A restarted router may have given the speakers new addresses
            if (rescan && now - lastRescan > 30) lastRescan = now else rescan = false
        }
        if (rescan) search()
        raise(); tick()
    }

    private fun reachable(host: String): Boolean {
        return ReconnectRules.ipv4(host) == null || parts.subnets().any { it.contains(host) }
    }

    // ------------------------------------------------------------------------------ volume

    /** The speakers the volume keys move (lock held). */
    private fun real() = live.values.filter { !it.isPhone && it.id !in leaving }

    /** Average volume of the speakers playing (friends' phones excluded), for Android's slider. */
    fun master(): Int = synchronized(gate) { real().map { volumeFor(it.id) }.let { if (it.isEmpty()) 50 else it.average().roundToInt() } }

    fun setVolume(id: String, volume: Int) {
        val v = volume.coerceIn(0, 100)
        if (setElsewhere(id, v)) return raise()
        synchronized(gate) { set(id, v) }
        volumeMoved()
    }

    private fun volumeMoved() {
        store.save()
        parts.showVolume(master())
        raise()
    }

    /** A volume picked here for a speaker this phone plays on, or will (lock held). */
    private fun set(id: String, v: Int) {
        store.volumes[id] = v
        if (v > 0) beforeMute.remove(id)
        val x = live[id] ?: return
        x.output?.changeVolume(v) ?: run { x.volumeChosen = true }
    }

    fun setMaster(target: Int) = move(target - master())

    /** Moves every speaker this phone plays on by the same amount, keeping their balance. */
    fun move(by: Int) {
        if (by == 0) return
        synchronized(gate) {
            val on = real()
            if (on.isEmpty()) return
            // Turning up while everything is muted: back to where the speakers were, a step louder
            if (by > 0 && beforeMute.isNotEmpty() && on.all { volumeFor(it.id) == 0 }) for (x in on) beforeMute[x.id]?.let { store.volumes[x.id] = it }
            for ((id, v) in together.move(on.associate { it.id to volumeFor(it.id) }, by, now)) set(id, v)
        }
        volumeMoved()
    }

    fun toggleMute(only: List<String>? = null) {
        synchronized(gate) {
            val ids = only ?: real().map { it.id }
            val mute = ids.any { volumeFor(it) > 0 }
            for (id in ids) {
                val v = volumeFor(id)
                if (!mute) set(id, beforeMute[id] ?: 20) else if (v > 0) { set(id, 0); beforeMute[id] = v }
            }
        }
        volumeMoved()
    }

    /** A playing speaker says its volume (when it starts, or changed by someone else). It isn't sent back. */
    internal fun onVolume(o: Output) {
        synchronized(gate) {
            if (dev.soundbeam.sync.AutoSync.measuring) return
            store.volumes[byOutput(o)?.id ?: return] = o.link.value
        }
        volumeMoved()
    }

    /** An AirPlay speaker's buttons or remote. */
    internal fun onRemote(o: Output, action: RemoteAction, volume: Int, media: (String) -> Unit) {
        val id = synchronized(gate) { byOutput(o)?.id } ?: return
        when (action) {
            RemoteAction.VOLUME_UP -> setVolume(id, volumeFor(id) + 5)
            RemoteAction.VOLUME_DOWN -> setVolume(id, volumeFor(id) - 5)
            // The speaker says what it changed to (its buttons, its app), or answers what this phone just sent it
            RemoteAction.SET_VOLUME -> o.reportVolume(volume)
            RemoteAction.TOGGLE_MUTE -> toggleMute(listOf(id))
            RemoteAction.PLAY_PAUSE -> media("toggle")
            else -> media(action.name.lowercase())
        }
    }

    /**
     * Makes this phone quiet while its sound can be heard from speakers, and takes the volume keys for them. Not before: a speaker
     * needs a moment to connect and to fill its buffer. Not for a friend's phone either: then both listen.
     */
    private fun updateQuiet() {
        var wait = 0.0
        val quiet = synchronized(gate) {
            letGoOfReplaced()
            val up = live.values.filter { !it.isPhone && (it.state == SpeakerState.PLAYING || it.state == SpeakerState.RECONNECTING) }
            wait = up.map { it.audibleAt - now }.filter { it > 0 }.minOrNull() ?: 0.0
            session != null && (pausing || up.any { now >= it.audibleAt } || dev.soundbeam.sync.AutoSync.measuring && up.isNotEmpty())
        }
        if (wait > 0) scope.launch { delay((wait * 1000).toLong() + 20); updateQuiet(); raise() }
        parts.quiet(quiet)
    }

    // ------------------------------------------------------------------------------ speakers this phone isn't playing on

    /** The list is on screen (or gone again): show the volume of the other speakers as it is now, and let it be changed. */
    fun watch(on: Boolean) {
        synchronized(gate) { watching = on; if (on) order = HashMap(store.used) }
        updateWatches()
    }

    private fun updateWatches() = SpeakerWatch.watch(synchronized(gate) { if (watching) memory.here.filter { it.key !in live } else emptyList() })

    private fun idsOf(id: String): List<String> = (group(id)?.options?.map { it.id }.orEmpty() + listOfNotNull(live[id]?.device?.id)).distinct()

    private fun setElsewhere(id: String, v: Int): Boolean {
        val ids = synchronized(gate) { if (id in live) return false; idsOf(id) }
        if (SpeakerWatch.setVolume(id, v)) return true
        val p = ids.takeIf { it.isNotEmpty() }?.let { peers?.playingOn(it) } ?: return false
        synchronized(gate) { asked[id] = v to now }
        peers?.setVolume(p.peerId, ids, v)
        return true
    }

    // ------------------------------------------------------------------------------ moving speakers between devices

    private fun nameFor(id: String) = group(id)?.name ?: chosen[id] ?: live[id]?.device?.name ?: id

    override val here: List<SpeakerHere>
        get() = synchronized(gate) {
            if (session == null) emptyList() else live.values.filter { !it.isPhone && it.id !in leaving && (it.state == SpeakerState.PLAYING || it.state == SpeakerState.CONNECTING) }
                .map { SpeakerHere(idsOf(it.id), nameFor(it.id), volumeFor(it.id)) }
        }

    private fun liveIdOf(ids: Collection<String>) = synchronized(gate) { live.keys.firstOrNull { id -> idsOf(id).any(ids::contains) } }
    override fun peerSetsVolume(ids: Collection<String>, volume: Int) { liveIdOf(ids)?.let { setVolume(it, volume) } }

    /** This phone stops playing there and leaves it off. When it was the last one, the music here pauses. */
    override suspend fun peerTakes(ids: Collection<String>, deviceName: String): Boolean {
        val id = liveIdOf(ids) ?: return false
        val name: String
        val last: Boolean
        val free: Job?
        synchronized(gate) {
            name = nameFor(id)
            last = live.values.all { it.isPhone || it.id == id }
            if (last) pausing = true
            free = drop(id)
        }
        Log.i(TAG, "speakers: $deviceName takes $name")
        if (last) {
            val why = "$name now plays from $deviceName. Your music here is paused."
            notice = why
            scope.launch { pauseThenStop(why) }
        } else updateQuiet()
        raise()
        withTimeoutOrNull(3_000) { free?.join() }
        return true
    }

    private suspend fun pauseThenStop(why: String) {
        parts.pauser.pauseForGood()
        val over = synchronized(gate) {
            pausing = false
            coming.isEmpty() && live.values.all { it.isPhone } // else a speaker was chosen here meanwhile
        }
        if (over) stop(why) else after()
    }

    /** Has the device of yours that plays on a speaker stop there first, so the two don't fight over it. */
    private suspend fun takeFromPeer(id: String) {
        val ids = synchronized(gate) { idsOf(id) }.ifEmpty { return }
        val p = peers?.playingOn(ids) ?: return
        val left = peers?.letGo(p.peerId, ids) == true
        // Without an answer the speaker still comes here: it plays for whoever asks last
        Log.i(TAG, "speakers: taking ${nameFor(id)} from ${p.peerName}${if (left) "" else " (it didn't answer)"}")
    }

    // ------------------------------------------------------------------------------ taken over by something else

    internal fun twinOf(d: Device): Renderer? = d.renderer ?: synchronized(gate) { memory.here.firstOrNull { g -> g.options.any { it.id == d.id } } }
        ?.options?.firstNotNullOfOrNull { it.renderer?.takeIf { r -> r.renderingControlUrl != null } }

    /** A speaker that dropped out: is something else playing on it now? Then it was taken over, and reconnecting would steal it back. */
    private fun checkTakenOver(x: Speaker) {
        val since = x.downSince
        val key = session?.streamKey ?: return
        scope.launch {
            delay(1_500) // the speaker needs a moment to show the end of one and the start of the other
            var by = peers?.playingOn(synchronized(gate) { idsOf(x.id) })?.peerName
            if (by == null) twinOf(x.device)?.let { r -> runCatching { Upnp.playing(r) }.getOrNull() }?.let { (state, uri) ->
                if ((state == "PLAYING" || state == "TRANSITIONING") && key !in uri && uri != x.ourUri) by = "Another device"
            }
            val who = by ?: return@launch
            val name = synchronized(gate) {
                if (x.state != SpeakerState.RECONNECTING || x.downSince != since || x.attempting || live[x.id] !== x) return@launch
                nameFor(x.id).also { _ -> drop(x.id) }
            }
            afterEnded(name, "$who plays on it now")
            updateQuiet(); raise()
        }
    }

    /** When no other speaker plays, the music here pauses (as an iPhone's does) instead of carrying on out of this phone. */
    private fun afterEnded(name: String, why: String) {
        synchronized(gate) {
            if (session == null) return
            if (live.values.any { !it.isPhone } || coming.isNotEmpty()) { notice = "$name: $why."; return }
        }
        scope.launch { pauseThenStop("$name: $why. Your music here is paused.") }
    }

    private fun noteOurUri(x: Speaker, o: Output) {
        if (o !is AirPlayOutput) return
        scope.launch {
            delay(4_000)
            val uri = twinOf(x.device)?.let { r -> runCatching { Upnp.playing(r).second }.getOrNull() } ?: return@launch
            synchronized(gate) { if (x.output === o) x.ourUri = uri }
        }
    }

    // ------------------------------------------------------------------------------ for the microphone sync and the pictures

    /** The speakers that play now, with their connection. */
    fun playingOutputs(): List<Triple<String, String, Output>> = synchronized(gate) {
        live.values.filter { it.state == SpeakerState.PLAYING }.mapNotNull { x -> x.output?.let { Triple(x.id, nameFor(x.id), it) } }
    }

    /** Exactly these speakers, in these states: for pictures and for tests that don't search. */
    internal fun demo(devices: List<Device>, states: Map<String, Pair<SpeakerState, String?>>) = synchronized(gate) {
        chosen.clear(); live.clear()
        memory.found(devices)
        repeat(2) { memory.searched(devices.map { it.id }.toSet()) { false } }
        lastSearch = Double.POSITIVE_INFINITY
        for ((id, s) in states) {
            chosen[id] = group(id)!!.name
            live[id] = Speaker(id, group(id)!!.chosen).apply { state = s.first; problem = s.second; audibleAt = 0.0 }
        }
    }

    private companion object {
        const val TAG = "SoundBeam"
        const val NEVER = Double.NEGATIVE_INFINITY
        const val WAIT_FOR_NETWORK = 15.0
        val now get() = SystemClock.elapsedRealtime() / 1000.0
    }
}
