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
import dev.soundbeam.Engine
import dev.soundbeam.Home
import dev.soundbeam.PickerActivity
import dev.soundbeam.R

/** Quick Settings tile: shows where this phone's sound plays, and a tap opens the list to change that. */
class HopTile : TileService() {
    override fun onStartListening() {
        Engine.init(applicationContext)
        val t = qsTile ?: return
        val on = Engine.home.board.value.places.filter { it.on }
        t.label = "Play on"
        t.state = if (on.any { it.id != Home.PHONE }) Tile.STATE_ACTIVE else Tile.STATE_INACTIVE
        t.subtitle = when (on.size) { 0 -> "This phone"; 1 -> on[0].name; else -> "${on[0].name} and ${on.size - 1} more" }
        t.updateTile()
    }

    @android.annotation.SuppressLint("StartActivityAndCollapseDeprecated") // only below Android 14
    override fun onClick() {
        val i = Intent(this, PickerActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (Build.VERSION.SDK_INT >= 34) startActivityAndCollapse(PendingIntent.getActivity(this, 5, i, PendingIntent.FLAG_IMMUTABLE))
        else @Suppress("DEPRECATION") startActivityAndCollapse(i)
    }

    companion object {
        fun refresh(c: Context) { runCatching { requestListeningState(c, ComponentName(c, HopTile::class.java)) } }

        /** Android 13 and later ask the user whether to add the tile (the app must be on screen). */
        fun requestAdd(c: Context) {
            if (Build.VERSION.SDK_INT < 33) return
            c.getSystemService(StatusBarManager::class.java).requestAddTileService(
                ComponentName(c, HopTile::class.java), "Play on", Icon.createWithResource(c, R.drawable.ic_speaker), c.mainExecutor,
            ) { }
        }
    }
}
