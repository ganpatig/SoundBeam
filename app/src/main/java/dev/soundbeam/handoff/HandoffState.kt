package dev.soundbeam.handoff

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.os.PowerManager
import android.os.SystemClock

data class PeerUi(
    val name: String, val android: Boolean, val hasHeadphones: Boolean, val playing: Boolean, val knowsHeadphones: Boolean,
    val online: Boolean = true,
    val call: Boolean = false,
    /** Each way to reach the device, Bluetooth first: true = works now, false = not right now, null = switched off (here or there). */
    val paths: List<Pair<String, Boolean?>> = listOf("Bluetooth" to true, "Wi-Fi" to true, "Internet" to true),
)

/** What the user changes in Android's own settings: read when the app comes to the front, not on every update. */
data class SystemChecks(
    val permissionsOk: Boolean = true,
    val backgroundAllowed: Boolean = true,
    /** The old BlueHop app is still installed (it would answer for this phone too). */
    val oldAppInstalled: Boolean = false,
) {
    companion object {
        fun read(c: Context) = SystemChecks(
            HandoffState.hasPermissions(c),
            c.getSystemService(PowerManager::class.java).isIgnoringBatteryOptimizations(c.packageName),
            runCatching { c.packageManager.getPackageInfo(HandoffState.OLD_APP, 0); true }.getOrDefault(false),
        )
    }
}

/** Everything the Headphones tab shows, read from the running service (or [demo] for screenshots). */
data class HandoffState(
    val code: String,
    val running: Boolean,
    val status: String,
    val headsets: List<Headset>,
    val selected: Headset?,
    val ownerName: String?,
    val busy: Boolean,
    val playingHere: Boolean,
    val peers: List<PeerUi>,
    val auto: Boolean,
    val system: SystemChecks = SystemChecks(),
    val useWifi: Boolean = true,
    val useBluetooth: Boolean = true,
    val useInternet: Boolean = true,
    val bluetoothState: String = "On",
    val headsetAnnounces: Boolean = false,
    val internetState: String = "Online",
    /** This build may restart Bluetooth (GitHub build); the Google Play build can't (see [BtControl.canToggle]). */
    val canToggle: Boolean = true,
) {
    val setUp get() = code.isNotEmpty()
    val connectedHere get() = selected?.connected == true

    companion object {
        /** Set by the screenshot test. */
        @Volatile var demo: HandoffState? = null

        const val OLD_APP = "dev.bluehop"

        /** The Bluetooth permissions switching needs ("Nearby devices"; on Android 10-11, location for Bluetooth LE). */
        fun permissions(): Array<String> = if (android.os.Build.VERSION.SDK_INT >= 31) arrayOf(
            Manifest.permission.BLUETOOTH_CONNECT, Manifest.permission.BLUETOOTH_SCAN, Manifest.permission.BLUETOOTH_ADVERTISE,
        ) else arrayOf(Manifest.permission.ACCESS_FINE_LOCATION)

        /** How Android names it in the permission dialog and in Settings. */
        val permissionName get() = if (android.os.Build.VERSION.SDK_INT >= 31) "Nearby devices" else "location"

        fun hasPermissions(c: Context) = permissions().all { c.checkSelfPermission(it) == PackageManager.PERMISSION_GRANTED }

        /** Cheap enough to call on every change the service reports: [system] comes from the caller. */
        fun read(c: Context, system: SystemChecks): HandoffState {
            demo?.let { return it }
            val prefs = HopService.prefs(c)
            val svc = HopService.instance
            val sel = svc?.selected()
            val peers = svc?.allPeers().orEmpty()
            val useWifi = prefs.getBoolean("useWifi", true)
            val useBluetooth = prefs.getBoolean("useBluetooth", true)
            val useInternet = prefs.getBoolean("useInternet", true)
            return HandoffState(
                code = prefs.getString("code", "")!!,
                running = svc != null,
                status = svc?.status ?: "",
                headsets = svc?.localHeadsets().orEmpty(),
                selected = sel,
                ownerName = sel?.let { s -> peers.firstOrNull { it.has(s.mac) }?.name },
                busy = svc?.busy == true,
                playingHere = svc?.playingHere == true,
                peers = peers.map { p ->
                    PeerUi(p.name, p.plat == "android", sel != null && p.has(sel.mac), p.playing,
                        sel == null || p.headsets.isEmpty() || p.headsets.containsKey(sel.mac),
                        online = p.online, call = p.call,
                        paths = listOf(
                            "Bluetooth" to p.fresh(Via.BLUETOOTH).takeUnless { !useBluetooth || p.bluetoothOff },
                            "Wi-Fi" to p.fresh(Via.WIFI).takeUnless { !useWifi || p.wifiOff },
                            "Internet" to p.fresh(Via.INTERNET).takeUnless { !useInternet || p.internetOff }))
                },
                auto = prefs.getBoolean("auto", true),
                system = system,
                useWifi = useWifi, useBluetooth = useBluetooth, useInternet = useInternet,
                bluetoothState = svc?.ble?.state ?: "Off",
                headsetAnnounces = sel != null && sel.mac in prefs.getStringSet("announcing", emptySet())!!,
                internetState = svc?.relay?.let { if (SystemClock.elapsedRealtime() < it.blockedUntil) "Limit" else it.state } ?: "Off",
                canToggle = c.applicationInfo.targetSdkVersion <= 32,
            )
        }

        /** Sample data for the README / Play screenshots. */
        fun sample(): HandoffState {
            val buds = Headset("407218BEC6BF", "OnePlus Buds Pro 3", true)
            return HandoffState(
                code = "K7Q2-M9XP", running = true, status = "",
                headsets = listOf(buds, Headset("74CA60245472", "Sony WH-1000XM5", false)),
                selected = buds, ownerName = null, busy = false, playingHere = true,
                peers = listOf(
                    PeerUi("Galaxy Book6", false, hasHeadphones = false, playing = false, knowsHeadphones = true,
                        paths = listOf("Bluetooth" to true, "Wi-Fi" to true, "Internet" to true)),
                    PeerUi("Office desktop", false, hasHeadphones = false, playing = false, knowsHeadphones = true,
                        paths = listOf("Bluetooth" to false, "Wi-Fi" to null, "Internet" to true)),
                ),
                auto = true,
            )
        }
    }
}
