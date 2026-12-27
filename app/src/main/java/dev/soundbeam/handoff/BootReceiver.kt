package dev.soundbeam.handoff

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent

/** Your devices stay together after a restart or an update, if there's a pair code. Nothing runs otherwise. */
class BootReceiver : BroadcastReceiver() {
    override fun onReceive(c: Context, i: Intent) {
        if (i.action == Intent.ACTION_BOOT_COMPLETED || i.action == Intent.ACTION_MY_PACKAGE_REPLACED) HopService.start(c)
    }
}
