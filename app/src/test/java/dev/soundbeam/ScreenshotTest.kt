package dev.soundbeam

import android.graphics.Bitmap
import android.graphics.Canvas
import android.graphics.LinearGradient
import android.graphics.Paint
import android.graphics.Shader
import android.os.SystemClock
import androidx.compose.foundation.Image
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.runtime.Composable
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.asImageBitmap
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.test.assertIsDisplayed
import androidx.compose.ui.test.hasScrollAction
import androidx.compose.ui.test.hasText
import androidx.compose.ui.test.junit4.createComposeRule
import androidx.compose.ui.test.onNodeWithContentDescription
import androidx.compose.ui.test.onNodeWithText
import androidx.compose.ui.test.performClick
import androidx.compose.ui.test.performScrollTo
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import com.github.takahirom.roborazzi.ExperimentalRoborazziApi
import com.github.takahirom.roborazzi.captureScreenRoboImage
import dev.soundbeam.core.Device
import dev.soundbeam.core.NowPlaying
import dev.soundbeam.core.PeerSpeaker
import dev.soundbeam.core.Protocol
import dev.soundbeam.core.SpeakerPeers
import dev.soundbeam.core.SpeakerState
import dev.soundbeam.core.SpeakerStatus
import dev.soundbeam.core.SpeakerWatch
import dev.soundbeam.handoff.Air
import dev.soundbeam.handoff.Devices
import dev.soundbeam.handoff.PretendBuds
import dev.soundbeam.handoff.PretendDevice
import dev.soundbeam.live.DualAudio
import dev.soundbeam.live.LiveReceiverState
import dev.soundbeam.live.LiveTiming
import dev.soundbeam.sync.AutoSync
import dev.soundbeam.sync.SyncState
import dev.soundbeam.ui.Page
import dev.soundbeam.ui.PickerSheet
import dev.soundbeam.ui.SoundBeamApp
import dev.soundbeam.ui.SoundBeamTheme
import org.junit.After
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.RuntimeEnvironment
import org.robolectric.annotation.Config
import org.robolectric.annotation.GraphicsMode
import java.io.ByteArrayOutputStream
import java.io.File

/**
 * Draws the real screens with made-up speakers and devices into docs/screenshots (used in the README and the releases).
 * Run: ./gradlew :app:testDebugUnitTest --tests dev.soundbeam.ScreenshotTest
 */
@RunWith(AndroidJUnit4::class)
@GraphicsMode(GraphicsMode.Mode.NATIVE)
@Config(sdk = [34], qualifiers = "w400dp-h860dp-xxhdpi")
class ScreenshotTest {
    @get:Rule val compose = createComposeRule()

    private val outDir = File(System.getProperty("screenshots.dir") ?: "build/screenshots").apply { mkdirs() }
    private val app get() = ApplicationProvider.getApplicationContext<android.app.Application>()

    private val living = Device("airplay:1", "Living Room", Protocol.AIRPLAY2, "10.0.0.11", 7000, model = "Apple HomePod")
    private val kitchen = Device("airplay:2", "Kitchen", Protocol.AIRPLAY2, "10.0.0.12", 7000, model = "Sonos Move 2")
    private val kitchenSonos = Device("upnp:2", "10.0.0.12 - Sonos Move 2", Protocol.SONOS, "10.0.0.12", 0, model = "Sonos Move 2")
    private val tv = Device("cast:3", "Upstairs TV", Protocol.CAST, "10.0.0.13", 8009, model = "Chromecast with Google TV")
    private val office = Device("heos:4", "Office", Protocol.HEOS, "10.0.0.14", 1255, model = "Denon AVR-X1700H")
    private val all = listOf(living, kitchen, kitchenSonos, tv, office)
    private val plays = SpeakerState.PLAYING to null

    private val air = Air()
    private val buds = PretendBuds(name = "OnePlus Buds")
    private lateinit var me: PretendDevice
    private lateinit var pc: PretendDevice

    @Before fun setUp() {
        Engine.init(app)
        Engine.phoneName = "Priya's Pixel 9"
        SpeakerWatch.pretend = true
        SpeakerWatch.status.value = mapOf("net:10.0.0.11" to SpeakerStatus(35, null), "net:10.0.0.12" to SpeakerStatus(30, null), "net:10.0.0.13" to SpeakerStatus(22, "YouTube"))
        Devices.prefs(app).edit().putString("code", "K7Q2-M9XP-4HDT").apply()
        me = PretendDevice(air, Engine.phoneName, buds)
        pc = PretendDevice(air, "Desk PC", buds)
        pc.radio.plat = "windows"
        buds.on = pc
        pc.hub.headphonesChanged(0)
        until("they know each other") { me.knows("Desk PC") && me.hub.ownerOf(buds.mac) != null }
        Devices.hub = me.hub
        Engine.notificationAccess.value = true
        Engine.nowPlaying.value = null
        Engine.setEq(List(10) { 0f })
    }

    @After fun tidy() {
        me.close(); pc.close(); air.close()
        Devices.hub = null
        Engine.speakers.peers = null
    }

    private fun song(title: String, artist: String, a: Int = 0xFFF7971E.toInt(), b: Int = 0xFFE94E77.toInt()) {
        Engine.nowPlaying.value = NowPlaying(title, artist, title, 210_000, 64_000, SystemClock.elapsedRealtime(), true, picture(a, b), "com.spotify.music")
    }

    private fun picture(a: Int, b: Int, size: Int = 300) = ByteArrayOutputStream().also { draw(a, b, size).compress(Bitmap.CompressFormat.JPEG, 90, it) }.toByteArray()
    private fun draw(a: Int, b: Int, size: Int): Bitmap = Bitmap.createBitmap(size, size, Bitmap.Config.ARGB_8888).also {
        val c = Canvas(it)
        val p = Paint().apply { shader = LinearGradient(0f, 0f, size.toFloat(), size.toFloat(), a, b, Shader.TileMode.CLAMP) }
        c.drawRect(0f, 0f, size.toFloat(), size.toFloat(), p)
        p.shader = null
        p.color = 0x66FFFFFF
        c.drawCircle(size / 2f, size / 2f, size * 0.27f, p)
    }

    private fun shoot(name: String, dark: Boolean = false, content: @Composable () -> Unit, then: () -> Unit = {}) {
        System.getProperty("screenshots.qualifiers")?.takeIf { it.isNotBlank() }?.let { RuntimeEnvironment.setQualifiers(it) }
        // The list is made in the background
        val before = Engine.home.changes.value
        Engine.home.redraw()
        until("the list is made") { Engine.home.changes.value > before }
        compose.setContent { SoundBeamTheme(dark = dark) { content() } }
        compose.waitForIdle()
        then()
        compose.waitForIdle()
        @OptIn(ExperimentalRoborazziApi::class)
        captureScreenRoboImage(File(outDir, "$name.png").path)
    }

    private fun playing() {
        Engine.speakers.demo(all, mapOf("net:10.0.0.11" to plays, "net:10.0.0.12" to plays))
        song("Golden Hour", "Kacey Musgraves")
    }

    @Test fun s1_list() {
        playing()
        shoot("1-playing", content = { SoundBeamApp(null) })
        compose.onNodeWithText("Golden Hour").assertIsDisplayed()
        compose.onNodeWithText("On Desk PC").assertIsDisplayed()
    }

    @Test fun s2_dark() {
        playing()
        song("Midnight City", "M83", 0xFF3A1C71.toInt(), 0xFFD76D77.toInt())
        shoot("2-dark", dark = true, content = { SoundBeamApp(null) })
    }

    /** Over whatever is on screen: from the tile, the notification or Android's volume panel. */
    @Test fun s3_sheet() {
        Engine.speakers.demo(all, mapOf("net:10.0.0.12" to plays))
        song("Golden Hour", "Kacey Musgraves")
        val behind = draw(0xFF134E5E.toInt(), 0xFF71B280.toInt(), 900).asImageBitmap()
        shoot("3-anywhere", content = { Box { Image(behind, null, Modifier.fillMaxSize(), contentScale = ContentScale.Crop); PickerSheet(null, {}, {}) } })
    }

    /** The PC plays in the living room, someone else on the TV, and one speaker is just connecting. */
    @Test fun s4_elsewhere() {
        Engine.speakers.peers = object : SpeakerPeers {
            override fun playingOn(ids: Collection<String>) = if ("airplay:1" in ids) PeerSpeaker("pc", "Desk PC", 35) else null
            override fun setVolume(peerId: String, ids: Collection<String>, volume: Int) {}
            override suspend fun letGo(peerId: String, ids: Collection<String>) = true
            override fun speakersChanged() {}
        }
        Engine.speakers.demo(all, mapOf("net:10.0.0.14" to (SpeakerState.CONNECTING to null)))
        shoot("4-other-devices", content = { SoundBeamApp(null) })
        compose.onNodeWithText("Desk PC plays here").assertIsDisplayed()
        compose.onNodeWithText("Connecting…").assertIsDisplayed()
        compose.onNodeWithText("Playing YouTube").assertIsDisplayed()
    }

    @Test fun s5_settings() {
        playing()
        shoot("5-settings", content = { SoundBeamApp(null, first = Page.SETTINGS) })
        compose.onNodeWithText("K7Q2-M9XP-4HDT").assertIsDisplayed()
        compose.onNodeWithText("Desk PC").assertIsDisplayed()
    }

    @Test fun s6_speakerSettings() {
        playing()
        shoot("6-speaker-settings", content = { SoundBeamApp(null, first = Page.SETTINGS) }) {
            compose.waitUntil(5_000) { compose.onAllNodes(hasText("Office")).fetchSemanticsNodes().isNotEmpty() }
            compose.onNodeWithContentDescription("Options of Kitchen").performScrollTo().performClick()
            compose.onNodeWithText("Office").performScrollTo()
        }
        compose.onNodeWithText("Delay, to line it up with the others: 0 ms").assertIsDisplayed()
    }

    @Test fun s7_sound() {
        Engine.setEq(dev.soundbeam.audio.Equalizer.PRESETS.getValue("Bass boost"))
        shoot("7-equalizer", content = { SoundBeamApp(null, first = Page.SOUND) })
    }

    @Test fun s8_together() {
        DualAudio.override = DualAudio.Kind.SAMSUNG
        DualAudio.overrideHeadphones = listOf("Galaxy Buds3 Pro", "Sony WH-1000XM5")
        val friend = Device("live:10.0.0.42", "Sam's Galaxy", Protocol.LIVE, "10.0.0.42", 12890, model = "Listening")
        Engine.speakers.demo(all + friend, mapOf("net:10.0.0.42" to plays))
        shoot("8-together", content = { SoundBeamApp(null, first = Page.TOGETHER) })
    }

    @Test fun s9_togetherListening() = listening("9-together-listening", LiveTiming(delay = 71, behind = 48, headphones = 0))

    @Test fun s9_togetherWithBluetooth() = listening("9-together-bluetooth", LiveTiming(delay = 262, behind = 241, headphones = 188))

    @Test fun s9_togetherWithAPhonesFilm() = listening("9-together-phone", LiveTiming(delay = 74, behind = 178, headphones = 0))

    private fun listening(name: String, timing: LiveTiming) {
        DualAudio.override = DualAudio.Kind.NONE
        DualAudio.overrideHeadphones = emptyList()
        LiveReceiverState.listening.value = true
        LiveReceiverState.sender.value = "Sam's Galaxy"
        LiveReceiverState.timing.value = timing
        shoot(name, content = { SoundBeamApp(null, first = Page.TOGETHER) }) {
            compose.onNodeWithText("I'm listening").performClick()
            compose.onNodeWithText("Stop listening").performScrollTo()
        }
        LiveReceiverState.timing.value = null
        LiveReceiverState.listening.value = false
        LiveReceiverState.sender.value = null
    }

    @Test fun s10_sync() {
        playing()
        AutoSync.state.value = SyncState.Done(listOf("Living Room: held back 2.10 s", "Upstairs TV: held back 0.80 s", "Kitchen: no delay (slowest)"), emptyList())
        shoot("10-sync", content = { SoundBeamApp(null, first = Page.SETTINGS) }) { compose.onNodeWithText("Equalizer").performScrollTo() }
        AutoSync.state.value = SyncState.Idle
    }

    /** The very first start: no pair code, Bluetooth not allowed yet. */
    @Test fun s11_firstStart() {
        Devices.prefs(app).edit().clear().apply()
        Devices.hub = null
        SpeakerWatch.status.value = emptyMap()
        Engine.speakers.demo(listOf(living, kitchen, tv), emptyMap())
        Engine.home.setVolume(Home.PHONE, 60)
        shoot("11-first-start", content = { SoundBeamApp(null, bluetoothAllowed = false) })
        compose.onNodeWithText("Allow").performClick()
        compose.onNode(hasScrollAction()).assertExists()
        compose.onNodeWithContentDescription("Settings").performClick()
        compose.onNodeWithText("Make a code here instead").assertExists()
    }
}
