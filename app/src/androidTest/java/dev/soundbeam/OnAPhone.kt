package dev.soundbeam

import android.app.Activity
import android.app.Instrumentation
import android.app.NotificationManager
import android.content.Intent
import android.graphics.Bitmap
import android.graphics.Rect
import android.media.AudioManager
import android.media.AudioManager.STREAM_MUSIC
import android.os.Build
import android.os.Bundle
import android.os.ParcelFileDescriptor
import android.os.PowerManager
import android.os.Process
import android.os.SystemClock
import android.view.InputDevice
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.accessibility.AccessibilityNodeInfo
import dev.soundbeam.audio.SAMPLE_RATE
import dev.soundbeam.core.Device
import dev.soundbeam.core.Protocol
import dev.soundbeam.handoff.Devices
import dev.soundbeam.handoff.Headphones
import dev.soundbeam.handoff.Headset
import dev.soundbeam.handoff.Hub
import dev.soundbeam.handoff.HubSettings
import dev.soundbeam.handoff.KnownPeer
import dev.soundbeam.handoff.KnownPeers
import dev.soundbeam.handoff.Net
import dev.soundbeam.handoff.Proto
import dev.soundbeam.handoff.playbackStarted
import dev.soundbeam.handoff.setCall
import dev.soundbeam.handoff.setPlaying
import dev.soundbeam.live.LiveProtocol
import dev.soundbeam.live.LiveReceiverService
import dev.soundbeam.live.LiveReceiverState
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import java.io.File
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.Socket
import java.util.concurrent.CopyOnWriteArrayList
import kotlin.math.abs
import kotlin.math.roundToInt

/**
 * Tests on a real Android: the real app and its windows, Android's own questions, real key presses and touches, and sound that
 * another app plays. Only the speakers are pretend ones, inside the app. It says what it sees, line by line:
 *
 *     adb shell appops set dev.soundbeam PROJECT_MEDIA allow
 *     adb shell am instrument -w -e only keys,switch dev.soundbeam.test/dev.soundbeam.OnAPhone
 */
class OnAPhone : Instrumentation() {
    private var only: List<String>? = null
    private var passed = 0
    private var failed = 0
    private val ui by lazy { uiAutomation }
    private val am by lazy { targetContext.getSystemService(AudioManager::class.java) }

    override fun onCreate(args: Bundle?) {
        super.onCreate(args)
        only = args?.getString("only")?.split(',')
        start()
    }

    override fun onStart() {
        super.onStart()
        runOnMainSync { Engine.init(targetContext.applicationContext) }
        val all = listOf<Pair<String, () -> Unit>>("questions" to ::questions, "keys" to ::keys, "others" to ::others, "down" to ::down, "dark" to ::dark, "switch" to ::switch, "locked" to { locked(asked = false) }, "locked-asked" to { locked(asked = true) }, "idle" to ::idle, "windows" to ::windows, "film" to ::film, "broken" to ::broken, "leave" to ::leave, "pc" to ::pc, "listen" to ::listen)
        for ((name, test) in all) if (only?.contains(name) ?: (name !in setOf("leave", "questions", "locked-asked", "pc", "listen", "broken"))) {
            say("--- $name")
            sh("input keyevent 224") // the screen is on
            sh("wm dismiss-keyguard")
            hardware = false
            try { test() } catch (e: Throwable) {
                failed++
                say("  FAILED ${e.message ?: e} at ${e.stackTrace.firstOrNull { "OnAPhone" in it.className }?.lineNumber}")
                shot("failed-$name")
                say("  on screen: " + texts().joinToString(" | ").take(600))
            }
        }
        finish(Activity.RESULT_OK, Bundle().apply { putString("stream", "$passed passed, $failed failed\n") })
    }

    // ------------------------------------------------------------------------------------------ what a person does

    private fun say(text: String) = sendStatus(0, Bundle().apply { putString("stream", text + "\n") })
    private fun check(what: String, ok: Boolean, seen: Any? = null) {
        if (ok) passed++ else failed++
        say((if (ok) "  ok     " else "  FAILED ") + what + (seen?.let { ": $it" } ?: ""))
    }

    private fun sh(command: String) = ParcelFileDescriptor.AutoCloseInputStream(ui.executeShellCommand(command)).use { String(it.readBytes()) }

    /** Press the phone's real keys, as its driver does. Slower to test, but with the screen off Android takes only those for keys. */
    private var hardware = false
        set(on) { if (on) require(keyboard.isNotEmpty()); field = on } // looked up before anything is timed
    private val keyboard by lazy {
        var at = ""
        sh("getevent -pl").lines().firstNotNullOf { l -> if ("add device" in l) at = l.substringAfter(": ").trim(); at.takeIf { "KEY_VOLUMEUP" in l } }
    }

    private fun key(code: Int, down: Boolean = true, up: Boolean = true, since: Long = SystemClock.uptimeMillis(), repeat: Int = 0) {
        if (hardware) {
            val k = when (code) { KeyEvent.KEYCODE_VOLUME_UP -> 115; KeyEvent.KEYCODE_VOLUME_DOWN -> 114; else -> 113 }
            for (v in listOfNotNull(if (down) 1 else null, if (up) 0 else null)) { sh("sendevent $keyboard 1 $k $v"); sh("sendevent $keyboard 0 0 0") }
            return
        }
        if (down) ui.injectInputEvent(KeyEvent(since, SystemClock.uptimeMillis(), KeyEvent.ACTION_DOWN, code, repeat, 0, -1, 0, 0, InputDevice.SOURCE_KEYBOARD), true)
        if (up) ui.injectInputEvent(KeyEvent(since, SystemClock.uptimeMillis(), KeyEvent.ACTION_UP, code, 0, 0, -1, 0, 0, InputDevice.SOURCE_KEYBOARD), true)
    }

    private fun press(code: Int, times: Int, every: Long = 130) = repeat(times) { key(code); Thread.sleep(every) }

    /** Holds a key as a finger does: Android repeats it every 50 ms, after 400. The number of times it counted as pressed. */
    private fun hold(code: Int, ms: Long): Int {
        val t = SystemClock.uptimeMillis()
        key(code, up = false, since = t)
        if (hardware) { // Android repeats it by itself
            Thread.sleep(ms)
            key(code, down = false)
            return 1 + ((SystemClock.uptimeMillis() - t - 400) / 50).toInt()
        }
        Thread.sleep(400)
        var n = 1
        while (SystemClock.uptimeMillis() - t < ms) { key(code, up = false, since = t, repeat = n++); Thread.sleep(50) }
        key(code, down = false, since = t)
        return n
    }

    private fun all(n: AccessibilityNodeInfo?, to: MutableList<AccessibilityNodeInfo>) {
        if (n == null) return
        to += n
        for (i in 0 until n.childCount) all(n.getChild(i), to)
    }
    private fun nodes() = ArrayList<AccessibilityNodeInfo>().also { all(ui.rootInActiveWindow, it) }
    private fun texts() = runCatching { nodes().mapNotNull { (it.text ?: it.contentDescription)?.toString() }.distinct() }.getOrDefault(emptyList())
    private fun find(vararg text: String) = nodes().firstOrNull { n -> text.any { it == n.text?.toString() || it == n.contentDescription?.toString() } }
    private fun sees(vararg text: String) = runCatching { find(*text) != null }.getOrDefault(false)

    private fun tap(vararg text: String, seconds: Double = 8.0) {
        var r = Rect()
        var at = 0.0
        until("on screen: ${text.joinToString(" or ")}", seconds) {
            // What slides in has arrived: it's been in the same place for a while
            val now = runCatching { Rect().also { find(*text)!!.getBoundsInScreen(it) } }.getOrNull()
            if (now == null || now != r) { at = clock(); if (now != null) r = now }
            Thread.sleep(40)
            now != null && clock() - at > 0.4
        }
        val t = SystemClock.uptimeMillis()
        for (a in listOf(MotionEvent.ACTION_DOWN, MotionEvent.ACTION_UP)) {
            val e = MotionEvent.obtain(t, SystemClock.uptimeMillis(), a, r.exactCenterX(), r.exactCenterY(), 0)
            e.source = InputDevice.SOURCE_TOUCHSCREEN
            ui.injectInputEvent(e, true)
            e.recycle()
        }
    }

    private fun shot(name: String) {
        val b = ui.takeScreenshot() ?: return
        File(targetContext.getExternalFilesDir(null), "$name.png").outputStream().use { b.compress(Bitmap.CompressFormat.PNG, 100, it) }
    }

    /** The emulated Android 17 falls over when one app opens straight over another (its graphics driver): there it's past the home screen. */
    private fun open(activity: String) {
        if (Build.VERSION.SDK_INT >= 37) { sh("input keyevent 3"); Thread.sleep(900) }
        sh("am start -n $activity")
    }
    private fun app() {
        open("${targetContext.packageName}/dev.soundbeam.MainActivity")
        until("SoundBeam is on screen", 15.0) { sees("Play on") }
    }

    /** Another app comes to the front and starts to play. */
    private fun other(asks: Boolean, film: Boolean = false) {
        open("${context.packageName}/dev.soundbeam.OtherApp --ez asks $asks --ez film $film")
        until("the other app is in front") { ui.rootInActiveWindow?.packageName == context.packageName }
        until("it plays") { am.isMusicActive }
    }

    /** Pretend speakers, on the app's list. */
    private fun speakers(vararg names: String) = names.mapIndexed { i, n -> PretendSpeaker(n, i + 1) }.onEach { it.remotePort = { Engine.speakers.currentSession()?.remotePort ?: 0 } }
        .also { s -> Engine.speakers.demo(s.map { it.device }, emptyMap()); Engine.home.redraw() }

    private fun PretendSpeaker.heard(seconds: Double = 15.0) = until("$name plays", seconds) { playing && packets.get() > 20 && lastSound > clock() - 0.3 }
    private fun ended() {
        runOnMainSync { Engine.speakers.playHere() }
        until("nothing plays on speakers") { !Engine.speakers.playing && Engine.speakers.currentSession() == null }
    }

    private val phoneSilent get() = am.isStreamMute(STREAM_MUSIC) && am.getStreamVolume(STREAM_MUSIC) <= 2

    /** The volume went only one way: it never jumped back on its own. */
    private fun oneWay(sent: List<Int>, up: Boolean) = sent.zipWithNext().all { (a, b) -> if (up) b >= a else b <= a }

    // ------------------------------------------------------------------------------------------ the tests

    /** The very first time, with all of Android's questions. Needs a fresh install, and nothing allowed over adb. */
    private fun questions() {
        val (kitchen) = speakers("Kitchen")
        val before = am.getStreamVolume(STREAM_MUSIC)
        other(asks = false)
        app()
        until("the speaker is on the list") { sees("Kitchen") }
        shot("first-start")
        tap("Kitchen")
        until("it explains Android's question") { sees("Continue") }
        shot("explains")
        tap("Continue")
        // The microphone, and on some versions notifications too, in either order
        val yes = arrayOf("Share screen", "Start", "Start now")
        until("Android's question about the screen", 25.0) {
            if (sees("While using the app")) tap("While using the app") else if (sees("Allow")) tap("Allow")
            Thread.sleep(300)
            sees(*yes)
        }
        shot("android-asks")
        say("  Android asks: " + texts().joinToString(" | ").take(400))
        tap(*yes)
        kitchen.heard()
        check("it plays after Android's questions", true)
        Thread.sleep(600)
        check("the phone itself is silent", phoneSilent, "volume ${am.getStreamVolume(STREAM_MUSIC)}")
        kitchen.loudest = 0
        Thread.sleep(500)
        check("the speaker gets the full sound", abs(kitchen.loudest - 16384) < 600, kitchen.loudest)
        shot("plays")
        ended()
        until("the phone's volume is back") { am.getStreamVolume(STREAM_MUSIC) == before && !am.isStreamMute(STREAM_MUSIC) }
        check("the phone's volume is back", true, before)
        kitchen.close()
    }

    /** The volume keys, in SoundBeam and with an app in front that leaves them to Android. */
    private fun keys() {
        val (kitchen) = speakers("Kitchen")
        val before = am.getStreamVolume(STREAM_MUSIC)
        other(asks = false)
        app()
        val t = clock()
        tap("Kitchen")
        kitchen.heard()
        check("plays without a question", true, "after %.1f s".format(clock() - t))
        until("the phone is silent") { phoneSilent }
        kitchen.loudest = 0
        Thread.sleep(600)
        check("full sound for the speaker while the phone is silent", abs(kitchen.loudest - 16384) < 600, kitchen.loudest)
        volumeKeys(kitchen, "in SoundBeam")
        other(asks = false)
        Thread.sleep(1200)
        volumeKeys(kitchen, "another app in front")
        shot("volume-panel")
        ended()
        until("the phone's volume is back") { am.getStreamVolume(STREAM_MUSIC) == before && !am.isStreamMute(STREAM_MUSIC) }
        check("the phone's volume is back", true, before)
        kitchen.close()
    }

    /** With an app in front that asks for the keys itself, like YouTube and Spotify: Android then moves the phone's own volume. */
    private fun others() {
        val (kitchen) = speakers("Kitchen")
        val before = am.getStreamVolume(STREAM_MUSIC)
        play(kitchen)
        other(asks = true)
        Thread.sleep(1200)
        volumeKeys(kitchen, "an app that asks for them")
        hardware = true
        volumeKeys(kitchen, "the same, with the phone's real keys")
        hardware = false
        Engine.setFullySilent(false)
        Thread.sleep(300)
        check("switched off: very quiet instead of silent", !am.isStreamMute(STREAM_MUSIC) && am.getStreamVolume(STREAM_MUSIC) == 1, am.getStreamVolume(STREAM_MUSIC))
        volumeKeys(kitchen, "the same, not silent")
        Engine.setFullySilent(true)
        ended()
        until("the phone's volume is back") { am.getStreamVolume(STREAM_MUSIC) == before && !am.isStreamMute(STREAM_MUSIC) }
        check("the phone's volume is back", true, before)
        kitchen.close()
    }

    private fun play(s: PretendSpeaker, asked: Boolean = false) {
        other(asks = false)
        app()
        tap(s.name)
        if (asked) tap("Share screen", "Start", "Start now")
        s.heard()
        until("the phone is silent") { phoneSilent }
    }

    /** @param repeats Android repeats a held key (not with the screen off, whatever plays) */
    private fun volumeKeys(s: PretendSpeaker, where: String, repeats: Boolean = true) {
        val up = KeyEvent.KEYCODE_VOLUME_UP
        val down = KeyEvent.KEYCODE_VOLUME_DOWN
        Engine.speakers.setMaster(40)
        until("the speaker is at 40") { s.volume == 40 }
        Thread.sleep(800) // longer than a hand moves between turning a slider and pressing a key
        s.sent.clear()
        val t = clock()
        key(up)
        until("$where: a press reaches the speaker") { s.sent.isNotEmpty() }
        val took = clock() - t
        Thread.sleep(130)
        press(up, 2)
        Thread.sleep(500)
        check("$where: 3 presses up", s.volume == 55, "40 to ${s.volume}, the first within ${(took * 1000).roundToInt()} ms, ${s.sent}")
        s.sent.clear()
        press(down, 2)
        Thread.sleep(500)
        check("$where: 2 presses down", s.volume == 45, "to ${s.volume}, ${s.sent}")
        s.sent.clear()
        val n = hold(up, 1000)
        Thread.sleep(700)
        val steps = (s.volume - 45) / 5
        // Never more than were pressed (how often Android itself repeats a key is only known roughly). This emulator is slower than any phone: it may miss one.
        check("$where: held up", oneWay(s.sent, true) && (s.volume == 100 || steps in (if (!repeats) 1 else if (hardware) n / 2 else n - 1)..(if (hardware) n + 2 else n)), "to ${s.volume} ($steps steps for $n), ${s.sent}")
        s.sent.clear()
        val top = s.volume
        val m = hold(down, 900)
        Thread.sleep(700)
        val at = s.volume
        // The phone's own volume has a step or two below: a press that comes before it's put back from there can't be seen (this emulator is slow at it)
        check("$where: held down", oneWay(s.sent, false) && at >= top - 5 * (if (hardware) m + 2 else m) && at <= maxOf(0, top - 5 * (if (!repeats) 1 else (m * if (hardware) 0.5 else 0.6).roundToInt())), "to $at (${(top - at) / 5} steps for $m), ${s.sent}")
        Thread.sleep(800)
        check("$where: it stays where it was let go", s.volume == at && Engine.speakers.master() == at, "${s.volume}, shown ${Engine.speakers.master()}")
        check("$where: the phone stays silent", phoneSilent || !Engine.fullySilent.value && am.getStreamVolume(STREAM_MUSIC) == 1, am.getStreamVolume(STREAM_MUSIC))
    }

    /** Volume down, held, again and again: there's only a step or two below where the phone's own volume waits. */
    private fun down() {
        val (kitchen) = speakers("Kitchen")
        play(kitchen)
        other(asks = true)
        for (silent in listOf(false, true)) {
            Engine.setFullySilent(silent)
            Thread.sleep(300)
            for (i in 1..6) {
                Engine.speakers.setMaster(100)
                until("the speaker is at 100") { kitchen.volume == 100 }
                Thread.sleep(500)
                kitchen.sent.clear()
                val n = hold(KeyEvent.KEYCODE_VOLUME_DOWN, 900)
                Thread.sleep(500)
                val steps = (100 - kitchen.volume) / 5
                check("${if (silent) "silent" else "very quiet"}, held down, $i", steps in (n * 0.6).roundToInt()..n && oneWay(kitchen.sent, false), "$steps steps for $n; the phone's own volume ${am.getStreamVolume(STREAM_MUSIC)}")
            }
        }
        ended()
        kitchen.close()
    }

    /** The screen is off, and the speaker has buttons of its own. */
    private fun dark() {
        val (kitchen) = speakers("Kitchen")
        play(kitchen)
        other(asks = true)
        sh("input keyevent 223")
        until("the screen is off") { !targetContext.getSystemService(PowerManager::class.java).isInteractive }
        Thread.sleep(1500)
        hardware = true
        volumeKeys(kitchen, "screen off", repeats = false)
        kitchen.press(70)
        until("the speaker's own buttons count") { Engine.speakers.master() == 70 }
        Thread.sleep(500)
        kitchen.sent.clear()
        key(KeyEvent.KEYCODE_VOLUME_UP)
        Thread.sleep(500)
        check("from there it goes on", kitchen.volume == 75, kitchen.sent)
        hardware = false
        sh("input keyevent 224")
        sh("wm dismiss-keyguard")
        ended()
        kitchen.close()
    }

    /** From one speaker to the other, two at once, and back, by touching the list. */
    private fun switch() {
        val (kitchen, bath) = speakers("Kitchen", "Bathroom")
        play(kitchen)
        kitchen.packets.set(0)
        val t = clock()
        tap("Bathroom")
        bath.heard()
        val took = clock() - t
        until("the kitchen is free") { !kitchen.playing }
        val gap = bath.firstSound - kitchen.lastSound
        check("moves to another speaker", kitchen.overlaps.get() == 0, "heard after %.1f s, silence between them %.2f s".format(took, maxOf(0.0, gap)))
        tap("Play on Kitchen too")
        kitchen.heard()
        Thread.sleep(300)
        check("both play", bath.playing && kitchen.playing)
        shot("two-speakers")
        kitchen.sent.clear(); bath.sent.clear()
        press(KeyEvent.KEYCODE_VOLUME_UP, 2)
        Thread.sleep(500)
        check("the keys move both", kitchen.sent.isNotEmpty() && bath.sent.isNotEmpty(), "${kitchen.sent} ${bath.sent}")
        val nm = targetContext.getSystemService(NotificationManager::class.java)
        val n = nm.activeNotifications.firstOrNull { it.notification.actions?.isNotEmpty() == true }?.notification
        val title = n?.extras?.getCharSequence("android.title")?.toString()
        check("the notification says where it plays", title == "Playing on Bathroom and Kitchen" || title == "Playing on Kitchen and Bathroom", title)
        Thread.sleep(10_000) // one that stops right after it began isn't tried again and again
        kitchen.drop()
        until("the kitchen comes back", 15.0) { kitchen.playing && kitchen.lastSound > clock() - 0.3 }
        check("a speaker that dropped out comes back", bath.playing)
        n?.actions?.firstOrNull()?.actionIntent?.send()
        until("the phone plays itself again") { !Engine.speakers.playing && !kitchen.playing && !bath.playing }
        until("its volume is back") { !am.isStreamMute(STREAM_MUSIC) && am.getStreamVolume(STREAM_MUSIC) > 2 }
        check("the notification's button brings it back to the phone", true)
        until("the notification is gone") { nm.activeNotifications.none { it.notification.actions?.isNotEmpty() == true } }
        kitchen.close(); bath.close()
    }

    /**
     * Android's sound system breaks down while a speaker plays, and twice more as soon as it's back: that's longer than Android
     * itself tries to bring a recording back. Needs root.
     */
    private fun broken() {
        val (kitchen) = speakers("Kitchen")
        play(kitchen)
        fun server() = sh("pidof audioserver").trim()
        val t = clock()
        repeat(3) {
            val old = server()
            sh("killall audioserver")
            until("Android's sound system starts again", 15.0) { server().let { it.isNotEmpty() && it != old } }
            if (it < 2) Thread.sleep(300)
        }
        val back = clock()
        until("the speaker plays again", 15.0) { kitchen.playing && kitchen.lastSound > back + 0.5 && kitchen.lastSound > clock() - 0.3 }
        check("the speaker plays on by itself", kitchen.overlaps.get() == 0, "%.1f s after Android's sound was back, which took %.1f s".format(clock() - back, back - t))
        Thread.sleep(2000)
        check("and the phone stays silent", phoneSilent && kitchen.playing && kitchen.lastSound > clock() - 0.3)
        press(KeyEvent.KEYCODE_VOLUME_UP, 2)
        Thread.sleep(500)
        check("the keys still work it", kitchen.sent.isNotEmpty(), kitchen.sent)
        ended()
        until("the phone's volume is back") { !am.isStreamMute(STREAM_MUSIC) && am.getStreamVolume(STREAM_MUSIC) > 2 }
        kitchen.close()
    }

    /** Does the sound go on when the phone locks? Newer Androids end a recording of the screen then, unless it's allowed for good. */
    private fun locked(asked: Boolean) {
        val (kitchen) = speakers("Kitchen")
        if (asked) sh("appops set ${targetContext.packageName} PROJECT_MEDIA default")
        play(kitchen, asked)
        other(asks = false)
        sh("locksettings set-pin 1234")
        try {
            sh("input keyevent 223")
            Thread.sleep(6000)
            val locked = targetContext.getSystemService(android.app.KeyguardManager::class.java).isDeviceLocked
            check("plays on while the phone is locked" + if (asked) ", having asked" else "", locked && kitchen.playing && kitchen.lastSound > clock() - 0.5, "locked: $locked, plays: ${kitchen.playing}, " + (Engine.home.board.value.notice ?: ""))
            if (kitchen.playing) {
                kitchen.sent.clear()
                press(KeyEvent.KEYCODE_VOLUME_UP, 2)
                Thread.sleep(400)
                check("the keys work while locked", kitchen.sent.size == 2, kitchen.sent)
            }
        } finally {
            sh("input keyevent 224")
            sh("locksettings clear --old 1234")
            sh("wm dismiss-keyguard")
            if (asked) sh("appops set ${targetContext.packageName} PROJECT_MEDIA allow")
        }
        ended()
        kitchen.close()
    }

    /** What it costs: while it plays, and with your devices paired when nothing happens and nothing is on screen. */
    private fun idle() {
        /** Processor time in that many seconds, and the threads that used most of it. */
        fun cost(seconds: Int): Pair<Long, String> {
            val a = Process.getElapsedCpuTime()
            val before = threads()
            Thread.sleep(seconds * 1000L)
            val ms = Process.getElapsedCpuTime() - a
            return ms to threads().mapValues { (n, v) -> v - (before[n] ?: 0) }.entries.sortedByDescending { it.value }.take(5).filter { it.value > 0 }.joinToString { "${it.key} ${it.value}" }
        }
        val (kitchen) = speakers("Kitchen")
        play(kitchen)
        other(asks = false)
        Thread.sleep(2000)
        for (i in 1..3) cost(6).let { (ms, who) -> say("  while playing on a speaker: %.1f %% of one core; ms: %s".format(ms / 60.0, who)) }
        ended()
        kitchen.close()
        runOnMainSync { Devices.setCode(targetContext, "K7Q2-M9XP-4HDT") }
        val t = clock()
        until("the keys are made", 60.0) { !Devices.prefs(targetContext).getString("pairKey", null).isNullOrEmpty() }
        say("  making the keys, once: %.1f s".format(clock() - t))
        sh("input keyevent 3")
        Thread.sleep(6000)
        cost(20).let { (ms, who) -> check("paired and idle", ms < 300, "$ms ms of processor time in 20 s; $who") }
        runOnMainSync { Devices.setCode(targetContext, "") }
    }

    /**
     * Watch together, from end to end: this phone sends a film's sound to itself. What plays here is captured, so the test hears
     * each of the film's clicks and, a moment later, the listener's copy of it: just as far behind the picture as for a friend.
     * Android's way from a player to the capture is up to 23 ms longer or shorter each time one starts, and no app can see that.
     * So film and listener start several times, and the numbers they show have to be right on the whole.
     */
    private fun film() {
        val ear = DatagramSocket(0, InetAddress.getByName("127.0.0.2")).apply { soTimeout = 200; receiveBufferSize = 1 shl 20 }
        val friends = listOf(Device("live:friend", "Friend", Protocol.LIVE, "127.0.0.1", LiveProtocol.AUDIO_PORT), Device("live:ear", "Ear", Protocol.LIVE, "127.0.0.2", ear.localPort))
        val listener = Intent(targetContext, LiveReceiverService::class.java)
        fun begin() {
            other(asks = false, film = true)
            app()
            targetContext.startForegroundService(listener)
            until("it listens") { LiveReceiverState.listening.value }
        }
        begin()
        Engine.speakers.demo(friends, emptyMap())
        Engine.home.redraw()
        fun id(name: String) = Engine.speakers.list().first { it.name == name }.id
        Engine.speakers.setVolume(id("Friend"), 40) // each echo is caught again, and weaker each time
        tap("Friend")
        until("the friend hears something", 20.0) { LiveReceiverState.timing.value != null }
        Engine.speakers.setVolume(id("Ear"), 100) // its address is a pretend speaker's too, so that one's volume is remembered
        runOnMainSync { Engine.speakers.add(id("Ear")) }
        val heard = ArrayList<Short>()
        val came = ArrayList<Pair<Int, Long>>() // so many frames had come, and when
        var due: Int? = null
        val buf = ByteArray(4096)
        fun listen(seconds: Double) {
            heard.clear()
            came.clear()
            val end = clock() + seconds
            while (clock() < end) {
                val p = DatagramPacket(buf, buf.size)
                try { ear.receive(p) } catch (_: java.net.SocketTimeoutException) { continue }
                val now = System.nanoTime()
                val pkt = LiveProtocol.decode(buf, p.length) ?: continue
                if (pkt.type == LiveProtocol.TYPE_DUE) due = pkt.text?.toIntOrNull()
                if (pkt.type != LiveProtocol.TYPE_AUDIO) continue
                for (i in pkt.pcm.indices step 2) heard += pkt.pcm[i]
                came += heard.size to now
            }
        }
        fun cost() = threads().filterKeys { it.startsWith("live") || it.startsWith("soundbeam-capt") }
        fun List<Double>.said() = joinToString(" ") { "%.0f".format(it) }
        val rate = SAMPLE_RATE
        val sound = ArrayList<Double>()
        val picture = ArrayList<Double>()
        repeat(4) { part ->
            if (part > 0) {
                targetContext.stopService(listener)
                until("it has stopped listening") { !LiveReceiverState.listening.value }
                begin()
            }
            until("the friend hears something", 20.0) { LiveReceiverState.timing.value?.behind != null }
            listen(4.5) // until it has settled
            val before = cost()
            listen(7.5)
            val after = cost()
            // The film's clicks are the loud ones, their first copies follow at 40 %
            val at = ArrayList<Int>()
            var i = 0
            while (i < heard.size) { if (abs(heard[i].toInt()) > 9_000) { at += i; i += rate / 2 } else i++ }
            val copies = at.mapNotNull { c -> (c + rate / 100 until minOf(heard.size, c + rate * 7 / 10)).firstOrNull { abs(heard[it].toInt()) in 2_500..9_000 }?.let { (it - c) * 1000.0 / rate } }.sorted()
            val shown = LiveReceiverState.timing.value
            // A click is seen when it's heard here, and the film's player says when that is
            val seen = sh("logcat -d -v raw -s OtherApp:I").trim().lines().last().substringAfterLast(' ').toLong()
            val pictures = at.map { c ->
                val (frames, t) = came.first { it.first > c }
                Math.floorMod(seen - t + (frames - c) * 1_000_000_000L / rate + 500_000_000L, 1_000_000_000L) / 1e6 - 500
            }.sorted()
            say("  part ${part + 1}: ${at.size} clicks, their copies ${copies.said()} ms later; it shows $shown")
            say("  their pictures show ${pictures.said()} ms after they are sent; it says $due")
            say("  load: " + after.entries.joinToString(", ") { (n, v) -> "$n ${"%.1f".format((v - (before[n] ?: v)) / 7.5)} ms/s" })
            check("every click is heard again", copies.size >= at.size - 1 && at.size >= 6, "${copies.size} of ${at.size}")
            shown?.behind?.let { if (copies.isNotEmpty()) sound += copies[copies.size / 2] - it }
            due?.let { if (pictures.isNotEmpty()) picture += pictures[pictures.size / 2] - it }
        }
        for ((what, off) in listOf("the sound is as late as the listener says" to sound, "the picture shows when the film's phone says" to picture))
            check(what, off.size == 4 && off.all { abs(it) < 45 } && abs(off.average()) < 20, off.joinToString(" ") { "%+.0f".format(it) } + " ms off")
        targetContext.stopService(listener)
        ended()
        ear.close()
        open("${context.packageName}/dev.soundbeam.OtherApp --ez close true")
    }

    /** Watch together with a film on the PC: its real code sends (WithThePhone.cs), at the pace of its real sound card. */
    private fun listen() {
        app()
        targetContext.startForegroundService(Intent(targetContext, LiveReceiverService::class.java))
        until("it listens") { LiveReceiverState.listening.value }
        until("the PC plays here", 60.0) { LiveReceiverState.timing.value != null }
        say("  ${LiveReceiverState.sender.value} plays here")
        until("the PC says when its picture shows") { LiveReceiverState.timing.value?.behind != null }
        val seen = ArrayList<Int>()
        repeat(35) { Thread.sleep(1000); LiveReceiverState.timing.value?.let { seen += it.behind ?: -999 } }
        say("  behind the picture: " + seen.joinToString(" "))
        check("it plays all the time", seen.size == 35 && LiveReceiverState.timing.value != null)
        until("the PC has stopped", 30.0) { LiveReceiverState.sender.value == null }
        check("it says so when the PC stops", LiveReceiverState.timing.value == null)
        targetContext.stopService(Intent(targetContext, LiveReceiverService::class.java))
    }

    /** Processor time of every thread, in ms. */
    private fun threads() = File("/proc/self/task").listFiles().orEmpty().mapNotNull { t ->
        runCatching { File(t, "stat").readText() }.getOrNull()?.let { s -> s.substringAfterLast(") ").split(' ').let { f -> "${s.substringAfter('(').substringBeforeLast(')')} ${t.name}" to (f[11].toLong() + f[12].toLong()) * 10 } }
    }.toMap()

    /** Every window opens and closes, also the list over another app, from the tile. */
    private fun windows() {
        val (kitchen) = speakers("Kitchen", "Bathroom")
        app()
        tap("Settings")
        until("the settings") { sees("Your devices") }
        shot("settings")
        tap("Make a code here instead", "Join another device")
        Thread.sleep(500)
        shot("settings-paired")
        key(KeyEvent.KEYCODE_BACK)
        tap("Watch together")
        until("watch together") { sees("Use your friend's phone") }
        shot("together")
        tap("Back")
        until("back on the list") { sees("Play on") }
        other(asks = false)
        val tile = "${targetContext.packageName}/dev.soundbeam.handoff.HopTile"
        sh("cmd statusbar add-tile $tile")
        Thread.sleep(1500)
        sh("cmd statusbar click-tile $tile")
        until("the list opens over the other app", 10.0) { sees("Open SoundBeam") }
        Thread.sleep(500)
        shot("anywhere")
        tap("Kitchen")
        kitchen.heard()
        check("plays from the list over another app", true)
        key(KeyEvent.KEYCODE_BACK)
        until("the other app is back in front") { ui.rootInActiveWindow?.packageName == context.packageName }
        sh("cmd statusbar remove-tile $tile")
        runOnMainSync { Devices.setCode(targetContext, "") }
        ended()
    }

    /**
     * Together with SoundBeam's real code for Windows, on the computer that runs this emulated phone: from here it's 10.0.2.2.
     * windows-tests/WithThePhone.cs is its half, and has to run at the same time.
     */
    private fun pc() {
        val ctx = targetContext
        val code = "K7Q2-M9XP-4HDT"
        val laptop = "10.0.2.2:${Proto.PORT}"
        val before = am.getStreamVolume(STREAM_MUSIC)
        val (kitchen) = speakers("Kitchen")
        runOnMainSync {
            Devices.setCode(ctx, code)
            // As if they had met before: what an emulated phone sends to everyone doesn't reach the computer
            Devices.prefs(ctx).edit().putString("knownPeers", """{"id-laptop":{"name":"Laptop","plat":"windows","at":"$laptop"}}""").commit()
            Devices.restart(ctx)
        }
        play(kitchen)
        until("the computer is here", 60.0) { Devices.hub?.peers()?.any { it.here } == true }
        check("the computer is here", true, Devices.hub!!.peers().first().name)

        // ---- speakers
        val id = Engine.speakers.list().first { it.name == "Kitchen" }.id
        fun kitchenThere() = Engine.speakers.list().first { it.id == id }
        Engine.speakers.setMaster(40)
        until("the computer turns it to 64", 40.0) { kitchen.volume == 64 && Engine.speakers.master() == 64 }
        Thread.sleep(1500)
        check("the computer turned this speaker to 64, and there it stays", kitchen.volume == 64 && Engine.speakers.master() == 64, kitchen.sent)
        press(KeyEvent.KEYCODE_VOLUME_UP, 2)
        until("74 after two presses") { kitchen.volume == 74 }
        until("the computer takes it", 30.0) { !Engine.speakers.playing }
        until("the connection to the speaker has ended") { !kitchen.playing }
        check("the computer took it", !kitchen.playing && "Laptop" in Engine.speakers.notice.orEmpty(), Engine.speakers.notice)
        until("the phone's volume is back") { am.getStreamVolume(STREAM_MUSIC) == before && !am.isStreamMute(STREAM_MUSIC) }
        until("the list says that the computer plays there", 15.0) { kitchenThere().let { it.peerName == "Laptop" && it.hasVolume } && texts().any { "Laptop" in it } }
        shot("computer-plays")
        Engine.home.setVolume(id, 30)
        Thread.sleep(2500)
        check("turned the computer's speaker to 30", kitchenThere().volume == 30, kitchenThere().volume)
        val t = clock()
        tap("Kitchen")
        kitchen.heard()
        check("took it back", kitchenThere().peerName == null, "heard after %.1f s".format(clock() - t))
        Thread.sleep(3000)
        ended()
        kitchen.close()

        // ---- headphones: a pretend pair that the computer keeps, and on both sides the real rules
        runOnMainSync { Devices.setCode(ctx, "") }
        fun buds(what: String) = Socket("10.0.2.2", 47899).use { it.getOutputStream().write("$what\n".toByteArray()); it.getInputStream().bufferedReader().readLine() }
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val known = KnownPeers({ null }, {}).also { it.change("id-laptop", KnownPeer("Laptop", "windows", laptop)) }
        val news = CopyOnWriteArrayList<String>()
        lateinit var hub: Hub
        hub = Hub(object : HubSettings {
            override val name = "Phone"
            override val follow = true
            override val headset: String? = null
            override val announcing = emptySet<String>()
            override fun addAnnouncing(mac: String) {}
        }, Net(ctx, "id-phone", code, known, scope), object : Headphones {
            override fun list() = listOf(Headset("A1B2C3D4E5F6", "Buds", buds("on") == "phone"))
            override suspend fun connect(mac: String) = (buds("connect") == "True").also { hub.headphonesChanged(0) }
            override suspend fun disconnect(mac: String) = (buds("disconnect") == "True").also { hub.headphonesChanged(0) }
            override val onlyByRestart = false
            override suspend fun off() = false
            override suspend fun on(mac: String?) = false
            override suspend fun pauseMusic() { buds("pause"); hub.setPlaying(false) }
        }, known, scope)
        hub.notify = { news += "${it.title}: ${it.text}" }
        hub.setPlaying(true)
        until("the computer has the headphones", 40.0) { buds("on") == "pc" }
        check("play pressed on the computer: the headphones went there", true)
        until("the phone's turn", 20.0) { buds("step") == "1" }
        Thread.sleep(1_200) // what starts in the first moment may be an app that carries on by itself
        val p = clock()
        hub.playbackStarted()
        hub.setPlaying(true)
        until("the headphones are here", 15.0) { buds("on") == "phone" }
        check("play pressed here: they came back", true, "after %.1f s".format(clock() - p))
        until("time for a call", 20.0) { buds("step") == "2" }
        hub.setPlaying(false)
        hub.setCall(true)
        until("the computer is done", 60.0) { buds("step") == "3" }
        check("during a call they stayed, until the computer's user tapped", buds("on") == "pc", news.joinToString(" | "))
        hub.close()
        scope.cancel()
    }

    /** Ends in the middle of playing, as if Android had killed the app. The phone gets its volume back with the next start. */
    private fun leave() {
        val (kitchen) = speakers("Kitchen")
        play(kitchen)
        check("plays", phoneSilent)
    }
}
