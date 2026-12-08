package dev.soundbeam.handoff

import android.app.PendingIntent
import android.app.StatusBarManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.drawable.Icon
import android.os.Build
import android.service.quicksettings.Tile
import android.service.quicksettings.TileService
import dev.soundbeam.MainActivity
import dev.soundbeam.R

/** Quick Settings tile: tap to bring the headphones to this phone. */
class HopTile : TileService() {
    override fun onStartListening() = update()

    @android.annotation.SuppressLint("StartActivityAndCollapseDeprecated") // only below Android 14, see below
    override fun onClick() {
        if (HopService.isSetUp(this)) {
            HopService.start(this, HopService.ACTION_REQUEST)
            update()
            return
        }
        // Not set up yet: open the Headphones tab instead of starting anything.
        val i = Intent(this, MainActivity::class.java).setAction(MainActivity.SHOW_HEADPHONES).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (Build.VERSION.SDK_INT >= 34) startActivityAndCollapse(PendingIntent.getActivity(this, 5, i, PendingIntent.FLAG_IMMUTABLE))
        else @Suppress("DEPRECATION") startActivityAndCollapse(i)
    }

    private fun update() {
        val t = qsTile ?: return
        val h = HopService.instance?.selected()
        t.label = "Headphones here"
        t.state = if (h?.connected == true) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        t.subtitle = HopService.instance?.status?.substringAfter(": ") ?: "Tap to move"
        t.updateTile()
    }

    companion object {
        fun refresh(c: Context) = runCatching { requestListeningState(c, ComponentName(c, HopTile::class.java)) }

        /** Android 13+ asks the user whether to add the tile (the app must be on screen). */
        fun requestAdd(c: Context) {
            if (Build.VERSION.SDK_INT < 33) return
            c.getSystemService(StatusBarManager::class.java).requestAddTileService(
                ComponentName(c, HopTile::class.java), "Headphones here",
                Icon.createWithResource(c, R.drawable.ic_hop), c.mainExecutor,
            ) { }
        }
    }
}
