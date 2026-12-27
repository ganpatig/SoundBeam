package dev.soundbeam

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.graphics.drawable.Icon
import dev.soundbeam.handoff.Devices
import dev.soundbeam.handoff.HopService
import dev.soundbeam.handoff.HopTile
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.launch
import java.util.concurrent.ConcurrentHashMap

/**
 * SoundBeam's one notification: where the sound plays, or where your headphones are. A tap opens the list. Android wants
 * one while SoundBeam hears this phone's sound, and while it keeps your devices together.
 */
object StatusNote {
    private const val ID = 1
    private const val NEWS_ID = 2
    private const val CHANNEL = "status"
    private const val NEWS = "stopped"
    private val services: MutableSet<Service> = ConcurrentHashMap.newKeySet()

    private data class Look(val icon: Int, val title: String, val text: String, val button: String? = null, val takes: String? = null)

    fun show(s: Service, type: Int) {
        services += s
        s.startForeground(ID, build(s, look()), type)
    }

    fun hide(s: Service) {
        services -= s
        s.stopForeground(Service.STOP_FOREGROUND_REMOVE) // stays while the other service shows it
    }

    private fun look(): Look {
        val b = Engine.home.board.value
        val on = b.places.filter { it.on && it.canJoin }
        if (on.isNotEmpty()) {
            val names = when (on.size) { 1 -> on[0].name; 2 -> "${on[0].name} and ${on[1].name}"; else -> "${on[0].name} and ${on.size - 1} more" }
            val how = if (on.any { !it.busy }) "Playing on" else if (on.any { it.note?.startsWith("Reconnecting") == true }) "Reconnecting to" else "Connecting to"
            return Look(R.drawable.ic_stat, "$how $names", b.notice ?: "Tap to choose where to play", "Play on this phone")
        }
        val h = Devices.hub
        val pair = h?.following ?: return Look(R.drawable.ic_stat, "SoundBeam", "Tap to choose where to play")
        val owner = if (pair.connected) null else h.ownerOf(pair.mac)
        val move = h.moving?.takeIf { !it.quiet }
        return when {
            move != null -> Look(R.drawable.ic_state_switching, pair.name, move.text)
            pair.connected -> Look(R.drawable.ic_state_here, "${pair.name} on this phone", "Tap to choose where to play")
            owner != null -> Look(R.drawable.ic_state_away, "${pair.name} on ${owner.name}", "They come here when you play something", "Move here", pair.mac)
            else -> Look(R.drawable.ic_state_idle, "Your devices are together", "Tap to choose where to play")
        }
    }

    private fun build(c: Context, l: Look): Notification {
        c.getSystemService(NotificationManager::class.java).createNotificationChannel(NotificationChannel(CHANNEL, "Where it plays", NotificationManager.IMPORTANCE_LOW).apply { setShowBadge(false) })
        val b = Notification.Builder(c, CHANNEL).setSmallIcon(l.icon).setContentTitle(l.title).setContentText(l.text).setContentIntent(picker(c)).setOngoing(true).setShowWhen(false)
        if (l.button != null) {
            val does = if (l.takes != null) HopService.take(c, l.takes)
                else PendingIntent.getService(c, 3, Intent(c, CaptureService::class.java).setAction(CaptureService.STOP), PendingIntent.FLAG_IMMUTABLE)
            b.addAction(Notification.Action.Builder(Icon.createWithResource(c, l.icon), l.button, does).build())
        }
        return b.build()
    }

    fun picker(c: Context): PendingIntent = PendingIntent.getActivity(c, 4, Intent(c, PickerActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK), PendingIntent.FLAG_IMMUTABLE)

    /** Keeps the notification and the Quick Settings tile as they should be: when something changes, and only then. */
    internal fun follow(c: Context, home: Home, scope: CoroutineScope) {
        scope.launch {
            val nm = c.getSystemService(NotificationManager::class.java)
            var shown: Look? = null
            var places: List<String>? = null
            var notice: String? = null
            home.board.collect { b ->
                val l = look()
                if (l != shown && services.isNotEmpty()) {
                    shown = l
                    nm.notify(ID, build(c, l))
                }
                val on = b.places.filter { it.on }.map { it.name }
                if (on != places) {
                    if (places != null) HopTile.refresh(c)
                    places = on
                }
                if (b.notice != notice) {
                    notice = b.notice
                    // Something ended by itself, and nobody is looking at SoundBeam: say why it's quiet
                    if (notice != null && !home.isOpen && b.places.none { it.on && it.canJoin && !it.busy }) tell(c, nm, notice!!) else nm.cancel(NEWS_ID)
                }
            }
        }
    }

    private fun tell(c: Context, nm: NotificationManager, text: String) {
        nm.createNotificationChannel(NotificationChannel(NEWS, "Why it stopped", NotificationManager.IMPORTANCE_LOW).apply { setShowBadge(false) })
        nm.notify(NEWS_ID, Notification.Builder(c, NEWS).setSmallIcon(R.drawable.ic_stat).setContentTitle("SoundBeam").setContentText(text)
            .setStyle(Notification.BigTextStyle().bigText(text)).setContentIntent(picker(c)).setAutoCancel(true).setTimeoutAfter(30 * 60_000L).build())
    }
}
