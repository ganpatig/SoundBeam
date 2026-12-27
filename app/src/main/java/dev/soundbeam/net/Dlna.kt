package dev.soundbeam.net

import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.net.wifi.WifiManager
import dev.soundbeam.core.Subnet
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.w3c.dom.Element
import java.io.IOException
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.HttpURLConnection
import java.net.Inet4Address
import java.net.InetAddress
import java.net.NetworkInterface
import java.net.SocketTimeoutException
import java.net.URL
import javax.xml.parsers.DocumentBuilderFactory

/** A UPnP device with an AVTransport service (DLNA renderer, Sonos player, HEOS speaker...). */
data class Renderer(
    val id: String,
    val name: String,
    val host: String,
    val manufacturer: String,
    val model: String,
    val avTransportUrl: String,
    val avTransportType: String,
    val renderingControlUrl: String?,
    val renderingControlType: String?,
) {
    val isSonos get() = manufacturer.contains("Sonos", ignoreCase = true)

    fun toJson(): org.json.JSONObject = org.json.JSONObject().put("id", id).put("name", name).put("host", host).put("maker", manufacturer).put("model", model)
        .put("av", avTransportUrl).put("avType", avTransportType).putOpt("rc", renderingControlUrl).putOpt("rcType", renderingControlType)

    companion object {
        fun fromJson(o: org.json.JSONObject) = Renderer(o.getString("id"), o.getString("name"), o.getString("host"), o.optString("maker"), o.optString("model"),
            o.getString("av"), o.getString("avType"), o.optString("rc").ifEmpty { null }, o.optString("rcType").ifEmpty { null })
    }
}


/** Finds UPnP renderers, Sonos players and HEOS hubs via SSDP multicast. */
object SsdpScanner {
    private val TARGETS = listOf(
        "urn:schemas-upnp-org:device:MediaRenderer:1",
        "urn:schemas-upnp-org:device:ZonePlayer:1",
        "urn:schemas-denon-com:device:ACT-Denon:1",
    )

    /** Tells of each speaker as it answers: a renderer with its description, or the address of a HEOS player. */
    suspend fun scan(ctx: Context, timeoutMs: Int = 3500, renderer: (Renderer) -> Unit, heos: (String) -> Unit): Unit = withContext(Dispatchers.IO) {
        val wifi = ctx.applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
        val lock = wifi.createMulticastLock("soundbeam-ssdp").apply {
            setReferenceCounted(false)
            acquire()
        }
        val seen = HashSet<String>()
        try {
            DatagramSocket().use { sock ->
                sock.soTimeout = 400
                val group = InetAddress.getByName("239.255.255.250")
                repeat(2) {
                    for (st in TARGETS) {
                        val msg = ("M-SEARCH * HTTP/1.1\r\n" +
                            "HOST: 239.255.255.250:1900\r\n" +
                            "MAN: \"ssdp:discover\"\r\n" +
                            "MX: 2\r\n" +
                            "ST: $st\r\n\r\n").toByteArray()
                        sock.send(DatagramPacket(msg, msg.size, group, 1900))
                    }
                }
                val end = System.currentTimeMillis() + timeoutMs
                val buf = ByteArray(4096)
                while (System.currentTimeMillis() < end) {
                    try {
                        val p = DatagramPacket(buf, buf.size)
                        sock.receive(p)
                        val headers = String(p.data, 0, p.length).lineSequence()
                            .mapNotNull { l -> l.indexOf(':').takeIf { it > 0 }?.let { l.substring(0, it).trim().uppercase() to l.substring(it + 1).trim() } }
                            .toMap()
                        val st = headers["ST"].orEmpty()
                        if (st.contains("ACT-Denon", ignoreCase = true)) {
                            p.address.hostAddress?.let { if (seen.add("heos:$it")) launch { heos(it) } }
                        } else {
                            val url = headers["LOCATION"] ?: continue
                            val from = p.address
                            if (seen.add(url)) launch { if (isFrom(url, from)) describe(url)?.let(renderer) }
                        }
                    } catch (_: SocketTimeoutException) {
                    }
                }
            }
        } finally {
            if (lock.isHeld) lock.release()
        }
    }

    /**
     * Whether a description's address is the device that answered. Anything on the network can answer a search, and
     * its answer mustn't make this phone fetch from, or send commands to, some other machine.
     */
    internal fun isFrom(location: String, from: InetAddress): Boolean {
        val u = runCatching { URL(location) }.getOrNull() ?: return false
        if (u.protocol != "http" || u.host.isEmpty()) return false
        return runCatching { InetAddress.getAllByName(u.host).any { it == from } }.getOrDefault(false)
    }

    private fun describe(location: String): Renderer? = try {
        val conn = URL(location).openConnection() as HttpURLConnection
        conn.connectTimeout = 3000
        conn.readTimeout = 3000
        conn.instanceFollowRedirects = false // a redirect would lead somewhere else than the speaker
        val xml = try { conn.inputStream.use(::readSmall) } finally { conn.disconnect() }
        parse(xml, location)
    } catch (e: Exception) {
        null
    }

    internal fun parse(xml: String, location: String): Renderer? = try {
        // Descriptions have no DOCTYPE; one could define entities that blow up or read other files.
        if (xml.contains("<!DOCTYPE", ignoreCase = true) || xml.contains("<!ENTITY", ignoreCase = true)) throw IOException("unexpected DOCTYPE")
        val doc = DocumentBuilderFactory.newInstance().newDocumentBuilder().parse(org.xml.sax.InputSource(java.io.StringReader(xml)))
        fun first(tag: String) = doc.getElementsByTagName(tag).item(0)?.textContent?.trim()
        val name = first("friendlyName") ?: "Unknown device"
        val udn = first("UDN") ?: location
        var av: Pair<String, String>? = null
        var rc: Pair<String, String>? = null
        val services = doc.getElementsByTagName("service")
        for (i in 0 until services.length) {
            val el = services.item(i) as? Element ?: continue
            val type = el.getElementsByTagName("serviceType").item(0)?.textContent?.trim() ?: continue
            val ctl = el.getElementsByTagName("controlURL").item(0)?.textContent?.trim() ?: continue
            val url = URL(URL(location), ctl)
            if (url.protocol != "http" || !url.host.equals(URL(location).host, ignoreCase = true)) continue // someone else's address
            val abs = url.toString()
            if (type.contains(":AVTransport:") && av == null) av = abs to type
            if (type.contains(":RenderingControl:") && rc == null) rc = abs to type
        }
        if (av == null) {
            null
        } else {
            Renderer(
                id = udn,
                name = name,
                host = URL(location).host,
                manufacturer = first("manufacturer").orEmpty(),
                model = first("modelName").orEmpty(),
                avTransportUrl = av.first,
                avTransportType = av.second,
                renderingControlUrl = rc?.first,
                renderingControlType = rc?.second,
            )
        }
    } catch (e: Exception) {
        null
    }
}

/** A speaker's answer (a few KB), or an error for anything much bigger. */
private fun readSmall(s: java.io.InputStream): String {
    val out = java.io.ByteArrayOutputStream()
    val buf = ByteArray(8192)
    while (true) {
        val n = s.read(buf)
        if (n < 0) return out.toString("UTF-8")
        out.write(buf, 0, n)
        if (out.size() > 256 * 1024) throw IOException("the answer is too long for a speaker's")
    }
}

/** Minimal UPnP AVTransport / RenderingControl client. */
object Upnp {
    fun setUriAndPlay(r: Renderer, uri: String, metadata: String) {
        soap(
            r.avTransportUrl, r.avTransportType, "SetAVTransportURI",
            listOf("InstanceID" to "0", "CurrentURI" to uri, "CurrentURIMetaData" to metadata),
        )
        soap(r.avTransportUrl, r.avTransportType, "Play", listOf("InstanceID" to "0", "Speed" to "1"))
    }

    fun didl(title: String, artist: String?, url: String, mime: String, artUrl: String?, sonosRadio: Boolean): String {
        val cls = if (sonosRadio) "object.item.audioItem.audioBroadcast" else "object.item.audioItem.musicTrack"
        return "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" " +
            "xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
            "xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\" " +
            "xmlns:r=\"urn:schemas-rinconnetworks-com:metadata-1-0/\">" +
            "<item id=\"soundbeam\" parentID=\"0\" restricted=\"1\"><dc:title>${esc(title)}</dc:title>" +
            (artist?.let { "<dc:creator>${esc(it)}</dc:creator><upnp:artist>${esc(it)}</upnp:artist>" } ?: "") +
            (artUrl?.let { "<upnp:albumArtURI>${esc(it)}</upnp:albumArtURI>" } ?: "") +
            "<upnp:class>$cls</upnp:class>" +
            (if (sonosRadio) "<desc id=\"cdudn\" nameSpace=\"urn:schemas-rinconnetworks-com:metadata-1-0/\">SA_RINCON65031_</desc>" else "") +
            "<res protocolInfo=\"http-get:*:$mime:*\">${esc(url)}</res></item></DIDL-Lite>"
    }

    fun stop(r: Renderer) {
        soap(r.avTransportUrl, r.avTransportType, "Stop", listOf("InstanceID" to "0"))
    }

    /**
     * Stops it if it still plays this phone's stream ([key] is in its address). Another app or device may have taken the
     * speaker over since: its music isn't SoundBeam's to stop.
     */
    fun stopOurs(r: Renderer, key: String) {
        val uri = runCatching { value(soap(r.avTransportUrl, r.avTransportType, "GetMediaInfo", listOf("InstanceID" to "0"), ASK_MS), "CurrentURI") }.getOrNull()
        if (uri.isNullOrEmpty() || key in uri) stop(r)
    }

    /** The speaker's own volume, 0-100 (0 while it's muted); null if it has no volume control. */
    fun getVolume(r: Renderer): Int? {
        val url = r.renderingControlUrl ?: return null
        val type = r.renderingControlType ?: return null
        val which = listOf("InstanceID" to "0", "Channel" to "Master")
        val v = value(soap(url, type, "GetVolume", which, ASK_MS), "CurrentVolume")?.toIntOrNull() ?: return null
        val mute = runCatching { value(soap(url, type, "GetMute", which, ASK_MS), "CurrentMute") }.getOrNull()
        if (mute == "1" || mute.equals("true", ignoreCase = true)) {
            muted.add(url)
            return 0
        }
        muted.remove(url)
        return v.coerceIn(0, 100)
    }

    /** Speakers last seen muted (by RenderingControl address): setting a volume takes that mute off. */
    private val muted: MutableSet<String> = java.util.concurrent.ConcurrentHashMap.newKeySet()

    /** Sets the volume and, for anything but 0, takes the mute off: else turning a muted speaker up does nothing. */
    fun setVolumeAndUnmute(r: Renderer, volume: Int) {
        setVolume(r, volume)
        val url = r.renderingControlUrl ?: return
        if (volume > 0 && muted.remove(url)) {
            soap(url, r.renderingControlType ?: return, "SetMute", listOf("InstanceID" to "0", "Channel" to "Master", "DesiredMute" to "0"), ASK_MS)
        }
    }

    /** What the speaker does now ("PLAYING", "STOPPED"...) and the address of what it plays. */
    fun playing(r: Renderer): Pair<String, String> {
        val state = value(soap(r.avTransportUrl, r.avTransportType, "GetTransportInfo", listOf("InstanceID" to "0"), ASK_MS), "CurrentTransportState").orEmpty()
        val uri = runCatching { value(soap(r.avTransportUrl, r.avTransportType, "GetMediaInfo", listOf("InstanceID" to "0"), ASK_MS), "CurrentURI") }.getOrNull().orEmpty()
        return state to uri
    }

    /** The title it plays now ("something" when it doesn't say), or null when it isn't playing. */
    fun nowPlaying(r: Renderer): String? {
        if (value(soap(r.avTransportUrl, r.avTransportType, "GetTransportInfo", listOf("InstanceID" to "0"), ASK_MS), "CurrentTransportState") != "PLAYING") return null
        // The metadata is XML inside the reply's XML.
        val meta = runCatching { value(soap(r.avTransportUrl, r.avTransportType, "GetPositionInfo", listOf("InstanceID" to "0"), ASK_MS), "TrackMetaData") }.getOrNull()
        return meta?.let { value(it, "title") }?.takeIf { it.isNotBlank() && it.length < 200 } ?: "something"
    }

    /** The text of the first [tag] in a reply, whatever its prefix. */
    internal fun value(xml: String, tag: String): String? =
        Regex("<(?:\\w+:)?$tag(?:\\s[^>]*)?>([^<]*)<").find(xml)?.groupValues?.get(1)?.let { unescape(it.trim()) }

    private val entity = Regex("&(#x?[0-9A-Fa-f]+|\\w+);")
    private fun unescape(s: String): String = entity.replace(s) { m ->
        when (val e = m.groupValues[1]) {
            "lt" -> "<"; "gt" -> ">"; "amp" -> "&"; "quot" -> "\""; "apos" -> "'"
            else -> {
                val code = if (e.startsWith("#x") || e.startsWith("#X")) e.substring(2).toIntOrNull(16) else if (e.startsWith("#")) e.substring(1).toIntOrNull() else null
                if (code != null && Character.isValidCodePoint(code)) String(Character.toChars(code)) else m.value
            }
        }
    }

    /** Questions are answered at once or not at all; a speaker that went away mustn't hold up the next one. */
    private const val ASK_MS = 3000

    fun setVolume(r: Renderer, volume: Int) {
        val url = r.renderingControlUrl ?: return
        val type = r.renderingControlType ?: return
        soap(
            url, type, "SetVolume",
            listOf("InstanceID" to "0", "Channel" to "Master", "DesiredVolume" to volume.coerceIn(0, 100).toString()),
        )
    }

    private fun soap(url: String, serviceType: String, action: String, args: List<Pair<String, String>>, timeoutMs: Int = 8000): String {
        val body = buildString {
            append("<?xml version=\"1.0\" encoding=\"utf-8\"?>")
            append("<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" ")
            append("s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>")
            append("<u:$action xmlns:u=\"$serviceType\">")
            args.forEach { (k, v) -> append("<$k>${esc(v)}</$k>") }
            append("</u:$action></s:Body></s:Envelope>")
        }
        val c = URL(url).openConnection() as HttpURLConnection
        try {
            c.requestMethod = "POST"
            c.connectTimeout = minOf(4000, timeoutMs)
            c.readTimeout = timeoutMs
            c.instanceFollowRedirects = false
            c.doOutput = true
            c.setRequestProperty("Content-Type", "text/xml; charset=\"utf-8\"")
            c.setRequestProperty("SOAPACTION", "\"$serviceType#$action\"")
            c.outputStream.use { it.write(body.toByteArray()) }
            val code = c.responseCode
            if (code !in 200..299) {
                val err = runCatching { c.errorStream?.use(::readSmall) }.getOrNull().orEmpty()
                val upnpCode = Regex("<errorCode>(\\d+)</errorCode>").find(err)?.groupValues?.get(1)
                throw IOException("$action failed (HTTP $code${upnpCode?.let { ", UPnP error $it" } ?: ""})")
            }
            return c.inputStream.use(::readSmall)
        } finally {
            c.disconnect()
        }
    }

    fun esc(s: String) = s.replace("&", "&amp;").replace("<", "&lt;").replace(">", "&gt;")
        .replace("\"", "&quot;").replace("'", "&apos;")
}

/** One IPv4 address of this phone, its network prefix, and whether it is on a LAN (Wi-Fi, Ethernet, hotspot) or a VPN. */
internal data class LocalAddress(val ip: String, val prefix: Int, val lan: Boolean, val vpn: Boolean)

/**
 * Chooses the address speakers should use to reach this phone. A VPN's never counts: Android reports a VPN that
 * runs over Wi-Fi as a Wi-Fi network too, but nothing on the Wi-Fi can reach its address (say 10.82.x.x), so a
 * speaker told to fetch the stream there tries for a while and gives up. With [near] (a speaker's address), the
 * address on that speaker's own network wins, the most specific network first.
 */
internal fun pickLocalAddress(candidates: List<LocalAddress>, near: String?): String? {
    val usable = candidates.filter { !it.vpn }
    if (near != null) {
        usable.filter { Subnet.parse("${it.ip}/${it.prefix}")?.contains(near) == true }
            .maxByOrNull { it.prefix }?.let { return it.ip }
    }
    return usable.firstOrNull { it.lan }?.ip
}

private val LAN_INTERFACES = listOf("wlan", "ap", "swlan", "eth")
private val VPN_INTERFACES = listOf("tun", "ppp", "ipsec", "wg", "utun")

/**
 * This phone's IPv4 address on the speakers' network - on [near]'s own network when given (a speaker's address):
 * Wi-Fi or Ethernet first (even while mobile data is Android's default network), then the phone's own hotspot,
 * then whatever is active. Never a VPN's address while there is another.
 */
fun localIpAddress(ctx: Context, near: String? = null): String? {
    val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
    val found = ArrayList<LocalAddress>()
    @Suppress("DEPRECATION")
    val networks = runCatching { cm.allNetworks.toList() }.getOrDefault(emptyList())
    for (n in networks) {
        val caps = cm.getNetworkCapabilities(n) ?: continue
        val vpn = caps.hasTransport(NetworkCapabilities.TRANSPORT_VPN)
        val lan = caps.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) || caps.hasTransport(NetworkCapabilities.TRANSPORT_ETHERNET)
        for (la in cm.getLinkProperties(n)?.linkAddresses.orEmpty()) {
            val a = la.address
            if (a is Inet4Address && !a.isLoopbackAddress) a.hostAddress?.let { found += LocalAddress(it, la.prefixLength, lan, vpn) }
        }
    }
    // Hotspot / tethering interfaces aren't Android "networks"; tunnels are VPNs whatever Android calls them
    val interfaces = runCatching { NetworkInterface.getNetworkInterfaces()?.toList().orEmpty() }.getOrDefault(emptyList())
    for (nif in interfaces) {
        if (runCatching { !nif.isUp || nif.isLoopback }.getOrDefault(true)) continue
        val lan = LAN_INTERFACES.any { nif.name.startsWith(it) }
        val vpn = VPN_INTERFACES.any { nif.name.startsWith(it) }
        for (ia in nif.interfaceAddresses) {
            val a = ia.address
            val ip = (a as? Inet4Address)?.takeIf { !it.isLoopbackAddress }?.hostAddress ?: continue
            if (found.none { it.ip == ip }) found += LocalAddress(ip, ia.networkPrefixLength.toInt(), lan, vpn)
        }
    }
    pickLocalAddress(found, near)?.let { return it }
    // The address this phone would send from to reach the speaker (nothing is sent)
    near?.let { routeSource(it) }?.let { ip -> if (found.none { it.ip == ip && it.vpn }) return ip }
    return found.firstOrNull { !it.vpn }?.ip ?: found.firstOrNull()?.ip
}

private fun routeSource(host: String): String? = runCatching {
    DatagramSocket().use { s ->
        s.connect(InetAddress.getByName(host), 9)
        (s.localAddress as? Inet4Address)?.takeIf { !it.isAnyLocalAddress && !it.isLoopbackAddress }?.hostAddress
    }
}.getOrNull()
