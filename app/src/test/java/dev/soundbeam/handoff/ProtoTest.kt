package dev.soundbeam.handoff

import androidx.test.ext.junit.runners.AndroidJUnit4
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import org.robolectric.annotation.Config
import kotlin.experimental.xor

/** The link between your devices: the same bytes as on Windows (PairingTests.cs has the same values). */
@RunWith(AndroidJUnit4::class) // for Android's own org.json
@Config(sdk = [34])
class ProtoTest {
    private val k = Proto.Keys("abcd-2345")
    private val at = 1_800_000_000L
    private fun ByteArray.hex() = joinToString("") { "%02X".format(it) }

    @Test fun messagesAreEncryptedAndCantBeChanged() {
        val json = "{\"type\":\"hello\",\"name\":\"Büro\"}"
        val p = Proto.seal(k, json, ByteArray(12))
        assertEquals("534233000000000000000000000000BD6D60FD6DB9266BAE7D55BAF75A9CC8D432D83B1606AFA20C70421CDC697EAB37C80D10BD43E53D9E4D8F6251DB14", p.hex())
        assertFalse(String(p, Charsets.ISO_8859_1).contains("hello"))
        assertEquals(json, Proto.open(Proto.Keys("ABCD 2345"), p)) // spaces, dashes and case don't matter
        assertNull(Proto.open(Proto.Keys("ABCD-2346"), p))
        for (i in p.indices) assertNull(Proto.open(k, p.copyOf().also { it[i] = it[i] xor 1 }))
        assertNull(Proto.open(k, ByteArray(0)))
        assertNull(Proto.open(k, p.copyOf(20)))
        assertFalse("never the same twice", Proto.seal(k, json).contentEquals(Proto.seal(k, json)))
    }

    private val want get() = JSONObject().put("type", "want").put("to", "phone1").put("id", "beef").put("h", "02AB5C445566").put("auto", true)
    private fun read(b: ByteArray, at: Long, self: String = "phone1") =
        Proto.readBeacon(k, self, b, { h -> "pc1".takeIf { Proto.hashText("pc1") == h } }, listOf("02AB5C445566"), at)

    @Test fun aBluetoothMessageSaysWhatItShould() {
        val b = Proto.beacon(k, "pc1", 0x1234, want, at)!!
        assertEquals("2EF476C302CCBD31E47235702D4824E8AD48CCC937F5AB9F", b.hex())
        val m = read(b, at)!!
        assertEquals(listOf("want", "pc1", "phone1", "beef", "02AB5C445566"), listOf("type", "from", "to", "id", "h").map(m::getString))
        assertTrue(m.getBoolean("auto"))
        assertFalse(m.has("connected"))
        assertEquals("another", read(b, at, "tablet")!!.getString("to"))
        assertNull("its own", read(b, at, "pc1"))
        assertNull("one it hasn't met", Proto.readBeacon(k, "phone1", b, { null }, emptyList(), at))
    }

    @Test fun aRecordedOneIsWorthNothingLater() {
        val b = Proto.beacon(k, "pc1", 1, want, at)!!
        for (d in -2..2) assertNotNull(read(b, at + d * 60))
        assertNull(read(b, at + 180))
        assertNull(read(b, at - 180))
    }

    /** No byte of two messages an hour apart is the same by more than chance: no fixed name, tag or number in them. */
    @Test fun nobodyCanFollowADeviceByItsBluetooth() {
        val a = Proto.beacon(k, "pc1", 1, want, at)!!
        val b = Proto.beacon(k, "pc1", 2, want, at + 3600)!!
        assertFalse(a.copyOf(4).contentEquals(b.copyOf(4)))
        assertTrue(a.indices.count { a[it] == b[it] } <= 3)
    }

    @Test fun newCodesAreHardToGuess() {
        val codes = List(20) { Proto.newCode() }.toSet()
        assertEquals(20, codes.size)
        assertTrue(codes.all { Proto.normalize(it).length == 12 })
    }
}
