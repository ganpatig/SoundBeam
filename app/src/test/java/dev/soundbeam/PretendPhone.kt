package dev.soundbeam

import android.app.Application
import androidx.test.core.app.ApplicationProvider
import dev.soundbeam.core.EngineParts
import dev.soundbeam.core.NetworkSession
import dev.soundbeam.core.NowPlaying
import dev.soundbeam.core.Pauser
import dev.soundbeam.core.SessionApp
import dev.soundbeam.core.SpeakerEngine
import dev.soundbeam.core.SpeakerState
import dev.soundbeam.core.SpeakerStore
import dev.soundbeam.core.SpeakerView
import dev.soundbeam.core.SpeakerWatch
import dev.soundbeam.core.Subnet
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.rules.ExternalResource
import org.robolectric.shadows.ShadowLog
import org.robolectric.shadows.ShadowSystemClock
import java.io.Closeable
import java.time.Duration
import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

/** Android's clock stands still in tests on a computer. With this it runs like a real one. */
class RealTime : ExternalResource() {
    @Volatile private var on = false
    private var runs: Thread? = null

    override fun before() {
        ShadowLog.stream = System.out // what the app logs is in the report of a test that fails
        on = true
        var last = System.nanoTime()
        runs = thread(isDaemon = true, name = "clock", priority = Thread.MAX_PRIORITY) {
            while (on) {
                Thread.sleep(1)
                val ms = (System.nanoTime() - last) / 1_000_000 // it counts whole milliseconds and would lose the rest
                if (ms > 0) ShadowSystemClock.advanceBy(Duration.ofMillis(ms))
                last += ms * 1_000_000
            }
        }
    }

    override fun after() {
        on = false
        runs?.join()
    }
}

/** A phone with SoundBeam and some pretend speakers: the real engine and the real AirPlay code, without Android's sound. */
class PretendPhone private constructor(val speakers: List<PretendSpeaker>, private val shares: Boolean) : Closeable {
    constructor(vararg names: String) : this(names.mapIndexed { i, n -> PretendSpeaker(n, i) }, false)
    /** Another device in the same home: it finds the same speakers. */
    constructor(other: PretendPhone) : this(other.speakers, true)

    private val ctx = ApplicationProvider.getApplicationContext<Application>()
    val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    val store = SpeakerStore(ctx.getSharedPreferences("phone-${count.incrementAndGet()}", 0))
    /** The phone itself is silent, and its volume keys move the speakers. */
    @Volatile var quiet = false
    /** What Android's volume panel shows. */
    @Volatile var panel = -1
    /** Android lets SoundBeam hear the phone's sound when it asks. */
    @Volatile var allows = true
    @Volatile var wifi = true
    /** Some apps are slow to pause (ms). */
    @Volatile var pauseTakes = 0L
    /** What happened to the music, in order. */
    val music = CopyOnWriteArrayList<String>()
    val media = CopyOnWriteArrayList<String>()
    @Volatile private var hears = false
    val listening get() = hears

    val engine: SpeakerEngine = SpeakerEngine(
        store,
        EngineParts(
            askForSound = { if (allows) scope.launch { hears = true; engine.soundReady(); hum() } else engine.soundRefused("You said no") },
            endSound = { hears = false },
            search = { found -> found(speakers.map { it.device }) },
            quiet = { quiet = it },
            showVolume = { panel = it },
            pauser = object : Pauser {
                override fun pause() { music += "pause" }
                override fun resume() { music += "resume" }
                override fun keepPaused() { music += "keep" }
                override suspend fun pauseForGood() { delay(pauseTakes); music += "stop" }
            },
            subnets = { if (wifi) listOf(Subnet.parse("127.0.0.1/8")!!) else emptyList() },
            session = {
                NetworkSession(ctx, object : SessionApp {
                    override val airPlayBufferMs = 500
                    override val airPlayId = Engine.airPlayId
                    override val song: NowPlaying? = null
                    override fun media(command: String) { media += command }
                }, it, scope)
            },
        ),
        scope,
    )

    init {
        Engine.init(ctx)
        SpeakerWatch.pretend = true
        if (!shares) for (s in speakers) s.remotePort = { engine.currentSession()?.remotePort ?: 0 }
        runBlocking { engine.search().join() }
    }

    /** A quiet hum in real time and in the blocks Android hands out, instead of what the phone plays. */
    private fun hum() = thread(isDaemon = true, name = "hum") {
        val pcm = ShortArray(2048) { (it * 7 % 200 - 100).toShort() }
        val bytes = ByteArray(4096)
        var next = clock()
        while (hears) {
            engine.write(pcm, pcm.size, bytes)
            next += 1024 / 44100.0
            (next - clock()).let { if (it > 0) Thread.sleep((it * 1000).toLong()) }
        }
    }

    fun view(i: Int): SpeakerView = engine.list().first { it.name == speakers[i].name }
    fun id(i: Int) = view(i).id
    /** A press of a volume key: one step of the phone's keys. */
    fun press(steps: Int) = engine.move(steps * VolumeKeys.STEP)

    /** What the list says and what the speakers really do, for a failure's message. */
    val story get() = speakers.indices.joinToString("; ") { i ->
        val s = speakers[i]
        view(i).let { "${s.name}: ${if (it.on) "on" else "off"} ${it.state} ${it.problem ?: ""}, really ${if (s.playing) "playing" else "silent"}, ${s.sessions} sessions, ${s.overlaps} overlaps" }
    }

    fun playOn(i: Int) {
        engine.play(id(i))
        untilHeard(i)
    }
    fun untilHeard(i: Int) = until("${speakers[i].name} plays ($story)") { view(i).state == SpeakerState.PLAYING }

    override fun close() {
        runBlocking { engine.stop()?.join() }
        hears = false
        scope.cancel()
        if (!shares) speakers.forEach { it.close() }
    }

    private companion object { val count = AtomicInteger() }
}
