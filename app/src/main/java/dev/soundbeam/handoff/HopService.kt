package dev.soundbeam.handoff

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.os.IBinder
import android.util.Log
import dev.soundbeam.Engine
import dev.soundbeam.R
import dev.soundbeam.StatusNote
import kotlinx.coroutines.launch

/**
 * Keeps your devices together while the app is closed, once a pair code is set: [Devices] does the work. Android doesn't let
 * an app hear of a call or a press of play otherwise. It holds nothing awake: without something happening it costs nothing.
 */
class HopService : Service() {
    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        Engine.init(applicationContext)
        StatusNote.show(this, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE)
        Devices.use(this, this)
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        StatusNote.show(this, ServiceInfo.FOREGROUND_SERVICE_TYPE_CONNECTED_DEVICE) // Android wants it after every start
        if (!Devices.paired(this)) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (intent?.action == TAKE) (intent.getStringExtra(MAC) ?: Devices.hub?.following?.mac)?.let { Engine.home.play("bt:$it") }
        return START_STICKY
    }

    override fun onDestroy() {
        StatusNote.hide(this)
        Devices.release(this)
        super.onDestroy()
    }

    companion object {
        /** Brings headphones here: [MAC], or the ones that follow you. */
        const val TAKE = "dev.soundbeam.handoff.REQUEST"
        private const val MAC = "mac"
        private const val NEWS = "hp_switch"
        private const val NEWS_ID = 11

        fun start(c: Context) {
            if (!Devices.paired(c)) return
            // From the app, after a restart, or from the notification: Android allows it then
            runCatching { c.startForegroundService(Intent(c, HopService::class.java)) }.onFailure { Log.w("SoundBeam", "devices", it) }
        }

        fun stop(c: Context) { c.stopService(Intent(c, HopService::class.java)) }

        fun take(c: Context, mac: String?): PendingIntent = PendingIntent.getForegroundService(c, if (mac == null) 1 else 2,
            Intent(c, HopService::class.java).setAction(TAKE).putExtra(MAC, mac), PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT)

        /** What just happened with the headphones: shown for a few seconds, without a sound. */
        fun tell(c: Context, n: News) {
            val nm = c.getSystemService(NotificationManager::class.java)
            nm.createNotificationChannel(NotificationChannel(NEWS, "Headphones moved", NotificationManager.IMPORTANCE_HIGH).apply { setSound(null, null); enableVibration(false); setShowBadge(false) })
            nm.notify(NEWS_ID, Notification.Builder(c, NEWS)
                .setSmallIcon(when (n.ok) { true -> R.drawable.ic_state_here; false -> R.drawable.ic_state_alone; null -> R.drawable.ic_hop })
                .setContentTitle(n.title).setContentText(n.text).setStyle(Notification.BigTextStyle().bigText(n.text))
                .setAutoCancel(true).setTimeoutAfter(if (n.ok == true) 4_000 else 15_000).setCategory(Notification.CATEGORY_STATUS)
                .apply { n.take?.let { setContentIntent(take(c, it)) } }.build())
        }
    }
}
