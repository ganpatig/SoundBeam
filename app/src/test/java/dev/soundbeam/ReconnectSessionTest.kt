package dev.soundbeam

import android.os.Looper
import androidx.test.core.app.ApplicationProvider
import androidx.test.ext.junit.runners.AndroidJUnit4
import dev.soundbeam.core.Device
import dev.soundbeam.core.OutputState
import dev.soundbeam.core.Protocol
import dev.soundbeam.core.StreamSession
import dev.soundbeam.core.Subnet
import dev.soundbeam.live.LiveProtocol
import dev.soundbeam.net.LanWatcher
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.Shadows.shadowOf
import org.robolectric.annotation.Config
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.Inet4Address
import java.net.NetworkInterface
import java.net.SocketTimeoutException
import java.time.Duration

/**
 * The whole drop-out story on a real session: a friend's phone (SoundBeam Live, plain UDP, so it
 * needs no device) is playing, Wi-Fi drops, the music pauses, Wi-Fi comes back, the speaker is
 * reconnected and the music carries on - and audio reaches the receiver again.
 */
@RunWith(AndroidJUnit4::class)
@Config(sdk = [34])
class ReconnectSessionTest {

    private fun lanAddress(): String? = NetworkInterface.getNetworkInterfaces().toList()
        .filter { runCatching { it.isUp && !it.isLoopback }.getOrDefault(false) }
        .flatMap { it.inetAddresses.toList() }
        .firstOrNull { it is Inet4Address && !it.isLinkLocalAddress }?.hostAddress

    private fun await(what: String, check: () -> Boolean) {
        val end = System.currentTimeMillis() + 8_000
        while (!check()) {
            if (System.currentTimeMillis() > end) throw AssertionError("Timed out waiting for: $what")
            Thread.sleep(25)
        }
    }

    @Test
    fun wifiDropPausesThenReconnectsAndResumes() {
        val ip = lanAddress()
        assumeTrue("needs a network interface with an IPv4 address", ip != null)
        val subnet = LanWatcher.localSubnets().firstOrNull { it.contains(ip!!) }
        assumeTrue("the address must be on a local subnet", subnet != null)

        val ctx = ApplicationProvider.getApplicationContext<android.content.Context>()
        Engine.init(ctx)
        val receiver = DatagramSocket(0)
        val dev = Device("live:$ip", "Friend's phone", Protocol.LIVE, ip!!, receiver.localPort)
        Engine.devices.value = listOf(dev)
        Engine.selected.value = setOf(dev.id)
        Engine.status.value = ""
        val session = StreamSession(ctx)
        Engine.session = session
        session.start()
        try {
            await("first connection") { Engine.outputStates.value[dev.id] is OutputState.Playing }

            // Wi-Fi drops: the speaker is marked as reconnecting and gets no more audio
            session.lanLost(listOf(subnet!!))
            val state = Engine.outputStates.value[dev.id]
            assertTrue("was $state", state is OutputState.Reconnecting)
            assertEquals(StreamSession.WIFI_LOST, (state as OutputState.Reconnecting).reason)
            assertNull(session.output(dev.id))
            assertEquals(listOf(dev), session.activeDevices()) // still part of the session

            // A moment later the music is paused, like on an iPhone
            shadowOf(Looper.getMainLooper()).idleFor(Duration.ofMillis(1_500))
            await("music paused") { Engine.status.value.startsWith("Wi-Fi lost") }

            // Wi-Fi is back: reconnected straight away, and the music carries on
            session.lanBack()
            await("reconnected") { Engine.outputStates.value[dev.id] is OutputState.Playing }
            await("music resumed") { Engine.status.value.startsWith("Reconnected") }

            // Audio reaches the receiver again
            receiver.soTimeout = 500
            val buf = ByteArray(2048)
            var gotAudio = false
            val end = System.currentTimeMillis() + 5_000
            while (!gotAudio && System.currentTimeMillis() < end) {
                session.onPcm(ShortArray(512), 512, ByteArray(1024))
                try {
                    val p = DatagramPacket(buf, buf.size)
                    receiver.receive(p)
                    gotAudio = LiveProtocol.decode(p.data, p.length)?.type == LiveProtocol.TYPE_AUDIO
                } catch (_: SocketTimeoutException) {
                }
            }
            assertTrue("no audio packet after reconnecting", gotAudio)
        } finally {
            session.stop()
            Engine.session = null
            Engine.selected.value = emptySet()
            Engine.devices.value = emptyList()
            Engine.status.value = ""
            receiver.close()
        }
    }

    @Test
    fun speakerSwitchedOffWhileReconnectingIsForgotten() {
        val ip = lanAddress()
        assumeTrue(ip != null)
        val subnet = LanWatcher.localSubnets().firstOrNull { it.contains(ip!!) }
        assumeTrue(subnet != null)

        val ctx = ApplicationProvider.getApplicationContext<android.content.Context>()
        Engine.init(ctx)
        val receiver = DatagramSocket(0)
        val dev = Device("live:$ip", "Friend's phone", Protocol.LIVE, ip!!, receiver.localPort)
        Engine.devices.value = listOf(dev)
        Engine.selected.value = setOf(dev.id)
        val session = StreamSession(ctx)
        Engine.session = session
        session.start()
        try {
            await("first connection") { Engine.outputStates.value[dev.id] is OutputState.Playing }
            session.lanLost(listOf(subnet!!))
            assertTrue(Engine.outputStates.value[dev.id] is OutputState.Reconnecting)

            session.removeOutput(dev.id)
            assertNull(Engine.outputStates.value[dev.id])
            assertTrue(session.activeDevices().isEmpty())

            // Wi-Fi back: nothing to reconnect
            session.lanBack()
            Thread.sleep(700)
            assertNull(Engine.outputStates.value[dev.id])
            assertNull(session.output(dev.id))
        } finally {
            session.stop()
            Engine.session = null
            Engine.selected.value = emptySet()
            Engine.devices.value = emptyList()
            Engine.status.value = ""
            receiver.close()
        }
    }
}
