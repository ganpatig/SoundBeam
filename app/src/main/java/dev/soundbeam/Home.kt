package dev.soundbeam

import android.util.Log
import dev.soundbeam.core.SpeakerEngine
import dev.soundbeam.core.SpeakerState
import dev.soundbeam.core.SpeakerView
import dev.soundbeam.handoff.Headset
import dev.soundbeam.handoff.Hub
import dev.soundbeam.handoff.Peer
import dev.soundbeam.handoff.bring
import dev.soundbeam.handoff.letGo
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch

enum class PlaceKind { PHONE, HEADPHONES, SPEAKER, TV, FRIEND }

/** Somewhere this phone's sound can play, as the list shows it. A finished picture: a change makes a new one. */
data class Place(
    /** "phone", "bt:" and a Bluetooth address, or a network speaker's id. */
    val id: String, val name: String, val kind: PlaceKind,
    /** This phone's sound plays there, or is about to. */
    val on: Boolean = false,
    /** Connecting, or on its way from another device. */
    val busy: Boolean = false,
    /** The second line: what's going on there. */
    val note: String? = null,
    /** The note says what went wrong. */
    val problem: Boolean = false,
    /** Shown as a slider. Also for a speaker one of your other devices plays on. */
    val volume: Int? = null,
    /** It can play together with others. */
    val canJoin: Boolean = false,
    /** One of your devices uses it: choosing it moves it here. */
    val from: String? = null,
)

/** Everything the list shows, at one moment. */
data class Board(val places: List<Place> = emptyList(), val notice: String? = null, val searching: Boolean = false)

/**
 * The one list of places this phone's sound can play: the phone itself, your Bluetooth headphones and speakers, and the
 * speakers and TVs on the network. Choosing one is all it takes, whatever kind it is and whichever of your devices uses it
 * now; what played before goes on until the new place can be heard. The same as Home.cs on Windows.
 *
 * The screens draw finished [Board]s, made on another thread, and never wait for anything here: every method returns at once.
 */
class Home(private val speakers: SpeakerEngine, private val phone: PhoneVolume, private val hub: () -> Hub?, private val scope: CoroutineScope) {
    private val now = MutableStateFlow(Board())
    val board: StateFlow<Board> get() = now
    /** Counts up when anything may have changed, for the settings. */
    val changes = MutableStateFlow(0)
    private val wake = Channel<Unit>(Channel.CONFLATED)
    @Volatile private var going: String? = null
    private val users = HashSet<Any>()

    /** One after the other, in the order they were made. */
    @OptIn(ExperimentalCoroutinesApi::class)
    private val hand = Dispatchers.IO.limitedParallelism(1)

    init {
        scope.launch {
            // Several changes within a blink make one picture
            for (x in wake) { delay(20); make() }
        }
        redraw()
    }

    fun redraw() { wake.trySend(Unit) }

    private fun make() {
        try {
            val h = hub()
            changes.value++
            now.value = draw(phone.output, h?.headsets.orEmpty(), h?.moving, { h?.ownerOf(it) }, speakers.list(), going, phone.percent, speakers.notice, speakers.isSearching)
        } catch (e: Exception) { Log.w("SoundBeam", "list", e) }
    }

    // ------------------------------------------------------------------------------ while the list is open

    val isOpen get() = synchronized(users) { users.isNotEmpty() }

    /** The list is on screen: look for speakers, ask the other devices, and follow every volume. */
    fun open(who: Any, on: Boolean) {
        val was: Boolean
        synchronized(users) {
            was = users.isNotEmpty()
            if (on) users += who else users -= who
            if (was == users.isNotEmpty()) return
        }
        phone.watch(if (on) ::redraw else null)
        scope.launch(hand) {
            speakers.watch(on)
            hub()?.watch(on)
            if (on) { redraw(); speakers.searchIfOld() }
        }
    }

    fun search() { scope.launch(hand) { hub()?.ask(); speakers.search() } }

    fun setVolume(id: String, volume: Int) {
        scope.launch(hand) { if (id == PHONE || id.startsWith(BT)) { phone.set(volume); redraw() } else speakers.setVolume(id, volume) }
    }

    // ------------------------------------------------------------------------------ choosing

    /**
     * Plays there, and only there.
     * @param panel opens Android's own list: only that can move this phone's sound from one connected thing to another
     */
    fun play(id: String, panel: () -> Unit = {}) {
        if (id != PHONE && !id.startsWith(BT)) {
            going = null
            scope.launch(hand) { speakers.play(id) }
            return
        }
        going = id
        redraw()
        scope.launch {
            try {
                if (id.startsWith(BT)) {
                    val mac = id.removePrefix(BT)
                    val h = hub() ?: return@launch
                    val here = h.headsets.any { it.mac == mac && it.connected }
                    // It didn't connect, or they changed their mind: the sound stays where it is
                    if (!here && !h.bring(mac) || going != id) return@launch
                    if (here && !isAt(phone.output, mac, h.headsets)) panel()
                } else if (phone.output.bluetooth) panel()
                if (speakers.playing) speakers.playHere()
            } catch (e: Exception) { Log.w("SoundBeam", "play", e) }
            finally {
                if (going == id) going = null
                redraw()
            }
        }
    }

    /** Plays there too, or no longer there. */
    fun toggle(id: String) {
        going = null
        scope.launch(hand) { if (board.value.places.any { it.id == id && it.on }) speakers.remove(id) else speakers.add(id) }
    }

    /** Lets go of headphones or a Bluetooth speaker here. */
    fun disconnect(id: String) { scope.launch { hub()?.letGo(id.removePrefix(BT)) } }

    companion object {
        const val PHONE = "phone"
        const val BT = "bt:"

        /** Puts the list together from what each part knows. */
        internal fun draw(
            out: PhoneOutput, headsets: List<Headset>, moving: Hub.Move?, ownerOf: (String) -> Peer?, net: List<SpeakerView>, going: String?, level: Int, notice: String?, searching: Boolean,
        ): Board {
            val places = ArrayList<Place>()
            val away = net.any { it.on && !it.isPhone }
            val atBluetooth = out.bluetooth && (headsets.isEmpty() || headsets.any { isAt(out, it.mac, headsets) })
            val here = if (going == null) !away && !atBluetooth else going == PHONE
            places += Place(PHONE, "This phone", PlaceKind.PHONE, here, note = if (out.wired) "Wired headphones" else null, volume = if (here) level else null)
            // Bluetooth isn't allowed for SoundBeam, but something's connected: then it's here without a name
            if (atBluetooth && headsets.isEmpty()) places += Place("bt:", "Bluetooth", PlaceKind.HEADPHONES, !away && going == null, volume = if (!away && going == null) level else null)
            for (h in headsets.sortedWith(compareByDescending<Headset> { it.worn }.thenBy { it.name })) {
                // A speaker that's here over Wi-Fi too shows once, as that: it sounds better, and more of them can play together
                if (!h.worn && !h.connected && net.any { sameDevice(h.mac, it.ids) }) continue
                val id = BT + h.mac
                val move = moving?.takeIf { !it.quiet && it.mac == h.mac }
                val on = if (going == null) !away && h.connected && isAt(out, h.mac, headsets) else going == id
                val owner = if (h.connected) null else ownerOf(h.mac)
                places += Place(
                    id, h.name, if (h.worn) PlaceKind.HEADPHONES else PlaceKind.SPEAKER, on, move != null || going == id, volume = if (on && h.connected) level else null, from = owner?.name,
                    note = move?.text ?: if (going == id) "Connecting…" else if (owner != null) "On ${owner.name}" else if (!h.worn) "Bluetooth" else if (h.connected && !on) "Connected" else null,
                )
            }
            for (v in net) {
                val on = v.on && going == null
                val wait = on && v.state != SpeakerState.PLAYING && v.state != SpeakerState.OFF
                places += Place(
                    v.id, v.name, if (v.isPhone) PlaceKind.FRIEND else if (v.isTv) PlaceKind.TV else PlaceKind.SPEAKER, on, wait,
                    volume = if (v.hasVolume && (on || !v.on)) v.volume else null, canJoin = true, from = v.peerName, problem = v.problem != null && !v.on,
                    note = when {
                        on && v.state == SpeakerState.NEEDS_PIN -> "Type the code it shows"
                        on && v.state == SpeakerState.RECONNECTING -> "Reconnecting…"
                        wait -> "Connecting…"
                        v.problem != null -> v.problem
                        v.peerName != null -> "${v.peerName} plays here"
                        v.doing != null -> "Playing ${v.doing}"
                        else -> null
                    },
                )
            }
            return Board(places, notice, searching)
        }

        /** This phone's sound goes to these headphones. Android doesn't always say to which: then it's the first that's connected. */
        internal fun isAt(out: PhoneOutput, mac: String, all: List<Headset>): Boolean {
            if (!out.bluetooth) return false
            val named = out.mac?.takeIf { m -> all.any { it.mac == m && it.connected } }
            return mac == (named ?: all.firstOrNull { it.connected && it.worn }?.mac ?: all.firstOrNull { it.connected }?.mac)
        }

        /** A speaker's Bluetooth and Wi-Fi addresses are neighbours: all but the last two digits are the same. */
        internal fun sameDevice(mac: String, ids: List<String>) =
            mac.length == 12 && ids.any { i -> i.filter { it in '0'..'9' || it in 'a'..'f' || it in 'A'..'F' }.contains(mac.take(10), ignoreCase = true) }
    }
}
