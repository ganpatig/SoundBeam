package dev.soundbeam.handoff

import android.content.SharedPreferences
import org.json.JSONObject
import java.security.GeneralSecurityException
import java.security.MessageDigest
import java.security.SecureRandom
import java.util.concurrent.ConcurrentHashMap
import javax.crypto.Cipher
import javax.crypto.Mac
import javax.crypto.SecretKeyFactory
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.PBEKeySpec
import javax.crypto.spec.SecretKeySpec

/**
 * What your devices say to each other, byte for byte the same as on Windows (Proto.cs, where the format is described).
 * Everything is encrypted with keys made from the pair code: someone else on the Wi-Fi, or near enough to hear the
 * Bluetooth, sees random bytes.
 *
 * Wi-Fi: "SB3", 12 random bytes, then the JSON message sealed with AES-256-GCM.
 * Bluetooth: an advertisement of 24 bytes: a tag that changes every half hour, one AES block, a signature with the minute.
 */
object Proto {
    const val PORT = 47810
    const val BEACON_SIZE = 24
    const val COMPANY = 0xFFFF
    private val MAGIC = "SB3".toByteArray()
    private val KINDS = listOf("hello", "want", "ok", "released", "busy", "who")
    private val random = SecureRandom()

    // ------------------------------------------------------------------------------ keys

    /**
     * Rounds of PBKDF2 between the pair code and the keys. Someone near can record a message and then try codes on their
     * own computer until one opens it: this makes every try cost 600,000 times as much. It takes a phone a moment, once.
     */
    private const val ROUNDS = 600_000

    private val masters = ConcurrentHashMap<String, ByteArray>()

    /** Where the result for the current code is kept between starts (the code itself is there too). */
    @Volatile var store: SharedPreferences? = null

    fun normalize(code: String) = code.uppercase().filter { it.isLetterOrDigit() }

    private fun master(code: String): ByteArray {
        val c = normalize(code)
        return masters.getOrPut(c) {
            val id = MessageDigest.getInstance("SHA-256").digest("soundbeam-code:$c".toByteArray()).hex()
            store?.getString("pairKey", null)?.split(':')?.takeIf { it.size == 2 && it[0] == id && it[1].length == 64 }?.get(1)?.bytes()
                ?: SecretKeyFactory.getInstance("PBKDF2WithHmacSHA256").generateSecret(PBEKeySpec(c.toCharArray(), "SoundBeam pair v2".toByteArray(), ROUNDS, 256))
                    .encoded.also { store?.edit()?.putString("pairKey", "$id:${it.hex()}")?.apply() }
        }
    }

    private fun ByteArray.hex() = joinToString("") { "%02x".format(it) }
    private fun String.bytes() = ByteArray(length / 2) { substring(it * 2, it * 2 + 2).toInt(16).toByte() }

    private fun hmac(key: ByteArray, vararg data: ByteArray): ByteArray =
        Mac.getInstance("HmacSHA256").run { init(SecretKeySpec(key, "HmacSHA256")); data.forEach { update(it) }; doFinal() }

    /** A key of its own for each use of the pair code, so none gives away another. */
    class Keys(code: String) {
        private val master = master(code)
        internal val message = SecretKeySpec(hmac(master, "message 3".toByteArray()), "AES")
        internal val block = SecretKeySpec(hmac(master, "beacon 3".toByteArray()).copyOf(16), "AES")
        internal val sign = hmac(master, "beacon signature 3".toByteArray())
        internal val tag = hmac(master, "beacon tag 3".toByteArray())
    }

    // ------------------------------------------------------------------------------ Wi-Fi

    fun seal(k: Keys, json: String, nonce: ByteArray = ByteArray(12).also(random::nextBytes)): ByteArray {
        val c = Cipher.getInstance("AES/GCM/NoPadding")
        c.init(Cipher.ENCRYPT_MODE, k.message, GCMParameterSpec(128, nonce))
        c.updateAAD(MAGIC)
        return MAGIC + nonce + c.doFinal(json.toByteArray())
    }

    /** The message, or null when it isn't from one of your devices or was changed on the way. */
    fun open(k: Keys, packet: ByteArray, length: Int = packet.size): String? {
        if (length < 3 + 12 + 16 + 2 || !packet.copyOf(3).contentEquals(MAGIC)) return null
        return try {
            val c = Cipher.getInstance("AES/GCM/NoPadding")
            c.init(Cipher.DECRYPT_MODE, k.message, GCMParameterSpec(128, packet, 3, 12))
            c.updateAAD(MAGIC)
            String(c.doFinal(packet, 15, length - 15))
        } catch (_: GeneralSecurityException) { null }
    }

    // ------------------------------------------------------------------------------ Bluetooth

    fun hashOf(id: String): ByteArray = MessageDigest.getInstance("SHA-256").digest(id.toByteArray()).copyOf(4)
    fun macHash(mac: String): ByteArray = MessageDigest.getInstance("SHA-256").digest("bluehop-mac:${mac.uppercase()}".toByteArray()).copyOf(3)
    fun hashText(id: String) = hashOf(id).joinToString("") { "%02X".format(it) }
    /** Request numbers are 4 hex digits, so they fit. */
    fun newRequestId(): String = "%04x".format(1 + random.nextInt(0xFFFF))

    private fun number(n: Long) = byteArrayOf(n.toByte(), (n shr 8).toByte(), (n shr 16).toByte(), (n shr 24).toByte())
    private fun tagAt(k: Keys, halfHour: Long) = hmac(k.tag, number(halfHour)).copyOf(4)
    private fun signAt(k: Keys, first20: ByteArray, minute: Long) = hmac(k.sign, first20, number(minute)).copyOf(4)

    /** Phones and PCs may be this many minutes apart. */
    private const val MINUTES_APART = 2

    /** The advertisement for a message, or null if it has no such form. */
    fun beacon(k: Keys, selfId: String, number: Int, m: JSONObject, at: Long = System.currentTimeMillis() / 1000): ByteArray? {
        val kind = KINDS.indexOf(m.optString("type"))
        if (kind < 0) return null
        val p = ByteArray(16)
        hashOf(selfId).copyInto(p, 0)
        p[4] = number.toByte(); p[5] = (number shr 8).toByte()
        if (kind == 0) {
            p[7] = ((if (m.optBoolean("playing")) 1 else 0) or (if (m.optBoolean("call")) 2 else 0)).toByte()
            m.optJSONArray("hs")?.let { hs -> (0 until hs.length()).map { hs.getJSONObject(it) }.firstOrNull { it.optBoolean("c") } }
                ?.let { macHash(it.optString("h")).copyInto(p, 8) }
        } else {
            var flags = kind
            if (m.optBoolean("force")) flags = flags or 0x10
            if (m.optBoolean("auto")) flags = flags or 0x20
            if (m.optBoolean("call")) flags = flags or 0x40
            if (m.optBoolean("connected")) flags = flags or 0x80
            p[6] = flags.toByte()
            if (m.has("to")) hashOf(m.getString("to")).copyInto(p, 7)
            m.optString("id").toIntOrNull(16)?.takeIf { it <= 0xFFFF }?.let { p[11] = it.toByte(); p[12] = (it shr 8).toByte() }
            m.optString("h").takeIf { it.isNotEmpty() }?.let { macHash(it).copyInto(p, 13) }
        }
        val first = tagAt(k, at / 1800) + Cipher.getInstance("AES/ECB/NoPadding").run { init(Cipher.ENCRYPT_MODE, k.block); doFinal(p) }
        return first + signAt(k, first, at / 60)
    }

    /**
     * An advertisement back to a message. Null if it isn't from one of your devices, is this phone's own, or comes from a
     * device it hasn't met yet.
     * @param idOf the device with this hash (8 hex digits), if known
     * @param macs the headphones this phone knows, to tell which one is meant
     */
    fun readBeacon(k: Keys, selfId: String, b: ByteArray, idOf: (String) -> String?, macs: List<String>, at: Long = System.currentTimeMillis() / 1000): JSONObject? {
        if (b.size != BEACON_SIZE) return null
        val tag = b.copyOf(4)
        if ((at / 1800 - 1..at / 1800 + 1).none { tagAt(k, it).contentEquals(tag) }) return null
        val first = b.copyOf(20)
        val sign = b.copyOfRange(20, 24)
        if ((at / 60 - MINUTES_APART..at / 60 + MINUTES_APART).none { MessageDigest.isEqual(signAt(k, first, it), sign) }) return null
        val p = Cipher.getInstance("AES/ECB/NoPadding").run { init(Cipher.DECRYPT_MODE, k.block); doFinal(b, 4, 16) }
        val flags = p[6].toInt() and 0xFF
        val kind = flags and 0x0F
        if (kind >= KINDS.size || p.copyOf(4).contentEquals(hashOf(selfId))) return null
        val from = idOf(p.copyOf(4).joinToString("") { "%02X".format(it) }) ?: return null
        fun u16(i: Int) = (p[i].toInt() and 0xFF) or ((p[i + 1].toInt() and 0xFF) shl 8)
        fun none(i: Int, n: Int) = (i until i + n).all { p[it].toInt() == 0 }
        fun mac(i: Int) = if (none(i, 3)) null else p.copyOfRange(i, i + 3).let { h -> macs.firstOrNull { macHash(it).contentEquals(h) } }
        // The number is negative, so it's never taken for a Wi-Fi message with the same one
        val m = JSONObject().put("type", KINDS[kind]).put("from", from).put("beacon", true).put("seq", -1L - u16(4))
        if (kind == 0) {
            m.put("playing", p[7].toInt() and 1 != 0).put("call", p[7].toInt() and 2 != 0)
            mac(8)?.let { m.put("hc", it) }
            return m
        }
        if (!none(7, 4)) m.put("to", if (p.copyOfRange(7, 11).contentEquals(hashOf(selfId))) selfId else "another")
        m.put("id", "%04x".format(u16(11))).put("h", mac(13) ?: "")
        m.put("force", flags and 0x10 != 0).put("auto", flags and 0x20 != 0).put("call", flags and 0x40 != 0)
        if (flags and 0x80 != 0) m.put("connected", true)
        return m
    }

    // ------------------------------------------------------------------------------ codes and addresses

    /** "02:AB:5C:44:55:66" -> "02AB5C445566" (the form Windows uses). */
    fun mac(address: String) = address.replace(":", "").uppercase()

    private const val ALPHABET = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"
    fun newCode(): String = String(CharArray(12) { ALPHABET[random.nextInt(ALPHABET.length)] }).chunked(4).joinToString("-")
}
