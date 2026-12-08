package dev.soundbeam.handoff

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Starts headphone switching after a restart or an update, if it was set up (nothing runs otherwise). */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(c: Context, i: Intent) {
        if (i.action != Intent.ACTION_BOOT_COMPLETED && i.action != Intent.ACTION_MY_PACKAGE_REPLACED) return
        if (HopService.isSetUp(c)) HopService.start(c)
    }
}
