package dev.soundbeam.handoff

import android.content.Context
import android.content.SharedPreferences
import android.media.AudioManager
import android.os.SystemClock
import android.view.KeyEvent
import kotlinx.coroutines.delay

/**
 * This phone's headphones, for [Hub]. Android keeps connecting them to itself: an app may ask, and on many phones nothing
 * happens. What always works is what a person would do: switch Bluetooth off and on.
 */
class PhoneHeadphones(ctx: Context, private val bt: BtControl, private val prefs: SharedPreferences, private val soundOnSpeakers: () -> Boolean) : Headphones {
    private val audio = ctx.getSystemService(AudioManager::class.java)

    override fun list() = bt.list()

    /** Android refused the last time this app asked to connect them: there's no point in asking again. */
    @Volatile private var refused = prefs.getBoolean(REFUSED, false)
    override val onlyByRestart get() = refused && bt.canToggle

    private suspend fun until(ms: Long, done: () -> Boolean): Boolean {
        val end = SystemClock.elapsedRealtime() + ms
        while (!done()) {
            if (SystemClock.elapsedRealtime() > end) return false
            delay(150)
        }
        return true
    }

    override suspend fun connect(mac: String): Boolean {
        if (!bt.enabled) return false
        val allowed = bt.tryConnect(mac)
        if (allowed == refused) {
            refused = !allowed
            prefs.edit().putBoolean(REFUSED, refused).apply()
        }
        return allowed && until(5_000) { bt.isConnected(mac) }
    }

    override suspend fun disconnect(mac: String) = !bt.isConnected(mac) || bt.tryDisconnect(mac) && until(3_000) { !bt.isConnected(mac) }

    override suspend fun off(): Boolean {
        if (!bt.canToggle) return false
        // Written down first: if the app ends now, Bluetooth is switched on again when it's back
        prefs.edit().putBoolean(OFF, true).commit()
        return bt.setEnabled(false) && until(5_000) { !bt.enabled }
    }

    override suspend fun on(mac: String?): Boolean {
        bt.setEnabled(true)
        prefs.edit().putBoolean(OFF, false).apply()
        return if (mac == null) until(5_000) { bt.enabled } else until(12_000) { bt.isConnected(mac) }
    }

    /** The app ended while Bluetooth was off for a moment. */
    fun repair() { if (prefs.getBoolean(OFF, false)) { bt.setEnabled(true); prefs.edit().putBoolean(OFF, false).apply() } }

    override suspend fun pauseMusic() {
        // What plays goes to the speakers: it has nothing to do with the headphones
        if (soundOnSpeakers() || !audio.isMusicActive) return
        for (a in listOf(KeyEvent.ACTION_DOWN, KeyEvent.ACTION_UP)) audio.dispatchMediaKeyEvent(KeyEvent(a, KeyEvent.KEYCODE_MEDIA_PAUSE))
        until(1_000) { !audio.isMusicActive }
    }

    private companion object {
        const val REFUSED = "hiddenConnectBlocked"
        const val OFF = "btOffForHandoff"
    }
}
