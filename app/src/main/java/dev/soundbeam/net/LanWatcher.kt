package dev.soundbeam.net

import android.content.Context
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkCapabilities
import android.net.NetworkRequest
import android.os.Handler
import android.os.Looper
import dev.soundbeam.core.Subnet
import java.net.Inet4Address
import java.net.NetworkInterface
import java.util.concurrent.ConcurrentHashMap

/**
 * Follows the phone's Wi-Fi and Ethernet networks while a speaker plays.
 *
 * [changed] is called when local networks went away (Wi-Fi dropped, out of range, or the phone's address changed), so
 * speakers there are gone at once, and when a network is usable again, so they're reconnected at once. [localSubnets] says
 * which networks there are. A phone hotspot isn't one of the networks that go, so speakers on it are never affected.
 */
class LanWatcher(ctx: Context, private val changed: () -> Unit) {
    private val cm = ctx.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
    private val main = Handler(Looper.getMainLooper())
    private val subnets = ConcurrentHashMap<Network, List<Subnet>>()
    private val validated = ConcurrentHashMap.newKeySet<Network>()
    private val backSoon = Runnable { changed() }
    @Volatile private var running = false

    private val callback = object : ConnectivityManager.NetworkCallback() {
        override fun onLinkPropertiesChanged(network: Network, lp: LinkProperties) {
            val now = v4(lp)
            val before = subnets.put(network, now).orEmpty()
            lost.removeAll(now.toSet())
            val gone = before.filter { it !in now }
            if (gone.isNotEmpty()) report(gone)
            if (now.any { it !in before }) {
                // Android sends app traffic over a new Wi-Fi network once it has checked it (a second
                // or two). Reconnect then - or after 3 s for networks without internet, never checked.
                if (network in validated) back() else {
                    main.removeCallbacks(backSoon)
                    main.postDelayed(backSoon, 3000)
                }
            }
        }

        override fun onCapabilitiesChanged(network: Network, caps: NetworkCapabilities) {
            if (caps.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) && validated.add(network)) back()
        }

        override fun onLost(network: Network) {
            validated.remove(network)
            subnets.remove(network)?.let { if (it.isNotEmpty()) report(it) }
        }
    }

    private fun report(gone: List<Subnet>) {
        if (!running) return
        // A subnet another network still has (Wi-Fi and Ethernet at once) is not lost
        val still = subnets.values.flatten().toSet()
        // Its interface can keep the address for a moment longer
        if (lost.addAll(gone.filter { it !in still })) changed()
    }

    private fun back() {
        if (!running) return
        main.removeCallbacks(backSoon)
        changed()
    }

    fun start() {
        running = true
        val request = NetworkRequest.Builder()
            .addTransportType(NetworkCapabilities.TRANSPORT_WIFI)
            .addTransportType(NetworkCapabilities.TRANSPORT_ETHERNET)
            .removeCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) // local-only Wi-Fi counts too
            .build()
        runCatching { cm.registerNetworkCallback(request, callback) }
    }

    fun stop() {
        running = false
        lost.clear()
        main.removeCallbacks(backSoon)
        runCatching { cm.unregisterNetworkCallback(callback) }
    }

    companion object {
        /** Networks that just went away, while [LanWatcher] follows them. */
        private val lost: MutableSet<Subnet> = ConcurrentHashMap.newKeySet()

        private fun v4(lp: LinkProperties): List<Subnet> = lp.linkAddresses.mapNotNull { la ->
            (la.address as? Inet4Address)?.takeIf { !it.isLoopbackAddress }?.let { Subnet.of(it.address, la.prefixLength) }
        }

        private val MOBILE = listOf("rmnet", "ccmni", "v4-", "dummy", "tun", "ppp", "pdp")

        /**
         * The IPv4 networks the phone can reach directly right now, from its network interfaces: Wi-Fi, Ethernet, the
         * phone's own hotspot and the phone itself - not mobile data or VPNs.
         */
        fun localSubnets(): List<Subnet> = runCatching {
            NetworkInterface.getNetworkInterfaces()?.toList().orEmpty()
                .filter { nif -> runCatching { nif.isUp }.getOrDefault(false) && MOBILE.none { nif.name.startsWith(it) } }
                .flatMap { nif ->
                    nif.interfaceAddresses.mapNotNull { ia ->
                        (ia.address as? Inet4Address)?.let { Subnet.of(it.address, ia.networkPrefixLength.toInt()) }
                    }
                }.filter { it !in lost }
        }.getOrDefault(emptyList())
    }
}
