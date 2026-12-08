package dev.soundbeam

import dev.soundbeam.core.MusicHold
import dev.soundbeam.core.MusicHold.Action
import dev.soundbeam.core.ReconnectRules
import dev.soundbeam.core.Subnet
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class ReconnectTest {

    @Test
    fun retriesStartQuickAndSettleAtThirtySeconds() {
        assertEquals(1_000, ReconnectRules.retryDelay(-1))
        assertEquals(1_000, ReconnectRules.retryDelay(0))
        assertEquals(2_000, ReconnectRules.retryDelay(1))
        assertEquals(4_000, ReconnectRules.retryDelay(2))
        assertEquals(30_000, ReconnectRules.retryDelay(5))
        assertEquals(30_000, ReconnectRules.retryDelay(500))
    }

    @Test
    fun parsesOnlyIpv4Literals() {
        assertEquals((192 shl 24) or (168 shl 16) or (1 shl 8) or 5, ReconnectRules.ipv4("192.168.1.5"))
        assertEquals(-1, ReconnectRules.ipv4("255.255.255.255"))
        assertNull(ReconnectRules.ipv4("192.168.1"))
        assertNull(ReconnectRules.ipv4("192.168.1.256"))
        assertNull(ReconnectRules.ipv4("192.168..1"))
        assertNull(ReconnectRules.ipv4("fe80::1"))
        assertNull(ReconnectRules.ipv4("Sonos-Move.local"))
        assertNull(ReconnectRules.ipv4("1.2.3.-4"))
    }

    @Test
    fun subnetsMatchHostsOnTheSameNetwork() {
        val home = Subnet.parse("192.168.1.23/24")!!
        assertTrue(home.contains("192.168.1.200"))
        assertTrue(home.contains("192.168.1.23"))
        assertFalse(home.contains("192.168.2.10"))
        assertFalse(home.contains("speaker.local"))

        val wide = Subnet.parse("10.0.5.9/16")!!
        assertTrue(wide.contains("10.0.200.1"))
        assertFalse(wide.contains("10.1.0.1"))

        assertTrue(Subnet.parse("172.16.0.1/0")!!.contains("8.8.8.8"))
        assertTrue(Subnet.parse("172.16.0.1/32")!!.contains("172.16.0.1"))
        assertFalse(Subnet.parse("172.16.0.1/32")!!.contains("172.16.0.2"))

        assertEquals(home, Subnet.of(byteArrayOf(192.toByte(), 168.toByte(), 1, 23), 24))
        assertNull(Subnet.parse("192.168.1.23/33"))
    }

    @Test
    fun nothingHappensWhileSpeakersPlay() {
        val hold = MusicHold()
        assertEquals(Action.NONE, hold.update(1_000, speakers = 0, down = 0))
        assertEquals(Action.NONE, hold.update(2_000, speakers = 2, down = 0))
        // One of two speakers dropping out keeps the music going on the other
        assertEquals(Action.NONE, hold.update(3_000, speakers = 2, down = 1))
        assertEquals(Action.NONE, hold.update(400_000, speakers = 2, down = 1))
        assertFalse(hold.holding)
    }

    @Test
    fun shortDropOutPausesThenCarriesOn() {
        val hold = MusicHold()
        assertEquals(Action.NONE, hold.update(10_000, 1, 1))
        assertEquals(Action.NONE, hold.update(10_999, 1, 1))
        assertEquals(Action.PAUSE, hold.update(11_000, 1, 1))
        assertTrue(hold.holding)
        assertEquals(Action.NONE, hold.update(20_000, 1, 1))
        assertEquals(Action.RESUME, hold.update(25_000, 1, 0))
        assertFalse(hold.holding)
        assertEquals(Action.NONE, hold.update(26_000, 1, 0))
    }

    @Test
    fun longDropOutLeavesMusicPausedUntilUserPressesPlay() {
        val hold = MusicHold()
        hold.update(1, 1, 1)
        assertEquals(Action.PAUSE, hold.update(1_001, 1, 1))
        assertEquals(Action.NONE, hold.update(31_000, 1, 1))
        assertEquals(Action.KEEP_PAUSED, hold.update(31_001, 1, 1))
        assertFalse(hold.holding)
        assertEquals(Action.NONE, hold.update(60_000, 1, 1)) // never paused twice
        assertEquals(Action.BACK, hold.update(90_000, 1, 0))
        assertEquals(Action.NONE, hold.update(91_000, 1, 0))
    }

    @Test
    fun givesUpAfterFiveMinutesOnce() {
        val hold = MusicHold()
        hold.update(1, 2, 2)
        assertEquals(Action.PAUSE, hold.update(1_001, 2, 2))
        assertEquals(Action.KEEP_PAUSED, hold.update(31_001, 2, 2))
        assertEquals(Action.NONE, hold.update(300_000, 2, 2))
        assertEquals(Action.STOP, hold.update(300_001, 2, 2))
        assertEquals(Action.NONE, hold.update(300_500, 2, 2))
        assertEquals(Action.NONE, hold.update(301_000, 2, 0))
    }

    @Test
    fun switchingOffTheMissingSpeakerLetsTheMusicGoOn() {
        val hold = MusicHold()
        hold.update(1, 1, 1)
        assertEquals(Action.PAUSE, hold.update(2_000, 1, 1))
        assertEquals(Action.RESUME, hold.update(3_000, speakers = 0, down = 0))
    }

    @Test
    fun aSecondDropOutPausesAgain() {
        val hold = MusicHold()
        hold.update(1, 1, 1)
        assertEquals(Action.PAUSE, hold.update(1_001, 1, 1))
        assertEquals(Action.RESUME, hold.update(5_000, 1, 0))
        assertEquals(Action.NONE, hold.update(60_000, 1, 1))
        assertEquals(Action.PAUSE, hold.update(61_000, 1, 1))
        // The five minutes count from the new drop-out, not the first one
        assertEquals(Action.KEEP_PAUSED, hold.update(91_000, 1, 1))
        assertEquals(Action.NONE, hold.update(359_999, 1, 1))
        assertEquals(Action.STOP, hold.update(360_000, 1, 1))
    }
}
