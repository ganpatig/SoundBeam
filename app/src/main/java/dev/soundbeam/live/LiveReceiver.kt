package dev.soundbeam.live

import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.net.wifi.WifiManager
import android.os.IBinder
import android.os.PowerManager
import android.os.Process
import android.os.SystemClock
import android.util.Log
import dev.soundbeam.Engine
import dev.soundbeam.MainActivity
import dev.soundbeam.R
import kotlinx.coroutines.flow.MutableStateFlow
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.SocketTimeoutException
import kotlin.concurrent.thread
import kotlin.math.abs
import kotlin.math.roundToInt

/** What the phone that listens is doing, for the UI. */
object LiveReceiverState {
    val listening = MutableStateFlow(false)
    val sender = MutableStateFlow<String?>(null)
    /** Null until something plays. */
    val timing = MutableStateFlow<LiveTiming?>(null)
    val error = MutableStateFlow<String?>(null)
}

/** How the sound fits the picture on the other device (all in ms). */
data class LiveTiming(
    /** From being sent to being heard. */
    val delay: Int,
    /** How far the sound is behind the picture; null: the other device can't say (it has an older SoundBeam). */
    val behind: Int?,
    /** What of it comes from the Bluetooth headphones themselves; 0 for others. */
    val headphones: Int,
) {
    /** Sound that's later than this is noticed by some people (ITU-R BT.1359). */
    val noticed get() = (behind ?: delay) > 125
}

/**
 * Plays what a friend's device sends with as little delay as this phone and its headphones allow, and never sooner than the
 * picture over there: see [LiveBuffer] for the network's part of it and [LiveTrack] for Android's.
 */
class LiveReceiver(private val name: String) {
    @Volatile private var running = false
    private var audio: DatagramSocket? = null
    private var discovery: DatagramSocket? = null
    @Volatile private var buffer: LiveBuffer? = null
    @Volatile private var senderAddr: InetAddress? = null
    @Volatile private var lastPacketAt = 0L
    @Volatile private var lastSoundAt = 0L
    /** So long after a sound is sent its picture shows (ms): the sender says it, see [LiveProtocol.TYPE_DUE]. */
    @Volatile private var due: Int? = null
    /** Notified when someone starts to send: until then the player sleeps. */
    private val someone = Object()

    fun start() {
        running = true
        audio = DatagramSocket(null).apply {
            reuseAddress = true
            receiveBufferSize = 256 * 1024
            soTimeout = 500
            bind(InetSocketAddress(LiveProtocol.AUDIO_PORT))
        }
        discovery = DatagramSocket(null).apply {
            reuseAddress = true
            broadcast = true
            soTimeout = 1000
            bind(InetSocketAddress(LiveProtocol.DISCOVERY_PORT))
        }
        thread(name = "live-net") { netLoop() }
        thread(isDaemon = true, name = "live-discovery") { discoveryLoop() }
        thread(name = "live-play") { playLoop() }
        LiveReceiverState.listening.value = true
    }

    fun stop() {
        running = false
        synchronized(someone) { someone.notifyAll() }
        audio?.close()
        discovery?.close()
        LiveReceiverState.listening.value = false
        gone()
    }

    private fun gone() {
        senderAddr = null
        due = null
        buffer?.clear()
        LiveReceiverState.sender.value = null
        LiveReceiverState.timing.value = null
    }

    private fun discoveryLoop() {
        val s = discovery ?: return
        val buf = ByteArray(64)
        while (running) {
            try {
                val p = DatagramPacket(buf, buf.size)
                s.receive(p)
                if (p.length != LiveProtocol.PROBE.size || !buf.copyOf(p.length).contentEquals(LiveProtocol.PROBE)) continue
                if (!LiveProtocol.isNearby(p.address)) continue
                val reply = JSONObject().put("name", name).put("port", LiveProtocol.AUDIO_PORT).put("kind", "phone").toString().toByteArray()
                s.send(DatagramPacket(reply, reply.size, p.address, p.port))
            } catch (_: SocketTimeoutException) {
            } catch (_: Exception) {
                if (!running) break
            }
        }
    }

    private fun netLoop() {
        val s = audio ?: return
        val buf = ByteArray(4096)
        while (running) {
            try {
                val p = DatagramPacket(buf, buf.size)
                s.receive(p)
                val pkt = LiveProtocol.decode(buf, p.length) ?: continue
                val from = p.address
                val now = SystemClock.elapsedRealtime()
                // Follow one sender at a time; a new one may take over after 2 s of silence.
                if (senderAddr != null && senderAddr != from && now - lastPacketAt < 2000) continue
                if (senderAddr != from) {
                    if (!LiveProtocol.isNearby(from)) continue
                    buffer?.clear()
                    due = null
                    senderAddr = from
                }
                lastPacketAt = now
                when (pkt.type) {
                    LiveProtocol.TYPE_INFO -> LiveReceiverState.sender.value = pkt.text?.take(60) ?: from.hostAddress
                    LiveProtocol.TYPE_DUE -> pkt.text?.toIntOrNull()?.let { if (it in -500..2_000) due = it }
                    LiveProtocol.TYPE_STOP -> gone()
                    LiveProtocol.TYPE_AUDIO -> {
                        val b = buffer?.takeIf { it.rate == pkt.sampleRate && it.channels == pkt.channels } ?: LiveBuffer(pkt.sampleRate, pkt.channels)
                        b.push(pkt.seq, pkt.pcm)
                        val rested = !sounds(now)
                        buffer = b
                        lastSoundAt = now
                        if (LiveReceiverState.sender.value == null) LiveReceiverState.sender.value = from.hostAddress
                        if (rested) synchronized(someone) { someone.notifyAll() }
                    }
                }
            } catch (_: SocketTimeoutException) {
                if (senderAddr != null && SystemClock.elapsedRealtime() - lastPacketAt > 3000) gone()
            } catch (_: Exception) {
                if (!running) break
            }
        }
    }

    /** Something has been playing lately: after half a minute without (a paused film), the output and the headphones may rest. */
    private fun sounds(now: Long) = senderAddr != null && buffer != null && now - lastSoundAt < 30_000

    private fun playLoop() {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO)
        var out: LiveTrack? = null
        var fed: LiveBuffer? = null
        var place: Int? = null
        var looked = 0L
        try {
            while (running) {
                val now = SystemClock.elapsedRealtime()
                val from = buffer
                if (from == null || !sounds(now)) {
                    out?.close()
                    out = null
                    LiveReceiverState.timing.value = null
                    synchronized(someone) { while (running && !sounds(SystemClock.elapsedRealtime())) someone.wait(5_000) }
                    continue
                }
                try {
                    if (out == null || fed !== from) {
                        out?.close()
                        out = null
                        // Called a game's sound: those are what Android hurries for, where the headphones can (from Android 14 on)
                        out = LiveTrack(from.channels, AudioAttributes.USAGE_GAME)
                        fed = from
                        place = null
                        looked = 0
                        lags.clear()
                        from.playAt(out.rate)
                    }
                    out.turn(from)
                    if (now - looked < 500) continue
                    looked = now
                    // Other headphones, or none any more: a new output that suits them
                    val d = out.device
                    if (d != null && place != null && d.id != place) {
                        Log.i(TAG, "listening: another output")
                        fed = null
                        continue
                    }
                    place = d?.id ?: place
                    out.tune()
                    line(out, from, bluetooth = d?.isBluetooth == true)
                } catch (e: RuntimeException) {
                    Log.w(TAG, "listening: no sound output: $e")
                    out?.close()
                    out = null
                    Thread.sleep(500)
                }
            }
        } catch (_: InterruptedException) {
        } finally {
            out?.close()
        }
    }

    private val lags = ArrayDeque<Double>()

    /** Lines the sound up with the picture as well as it goes, and says how well that is. */
    private fun line(out: LiveTrack, from: LiveBuffer, bluetooth: Boolean) {
        out.latency()?.let { if (lags.size == 9) lags.removeFirst(); lags.addLast(it) }
        // Not every phone can say, and none at once: then what's usual
        val ownPart = out.waits()
        val lag = if (lags.isEmpty()) ownPart + (if (bluetooth) 200 else 40) else lags.sorted()[lags.size / 2]
        val due = due
        from.wish = if (due == null) 0.0 else due - ON_THE_WAY - lag
        val waits = from.waits() ?: return
        val delay = ON_THE_WAY + waits + lag
        val now = LiveTiming(delay.roundToInt(), due?.let { (delay - it).roundToInt() }, if (bluetooth) (lag - ownPart).roundToInt().coerceAtLeast(0) else 0)
        val shown = LiveReceiverState.timing.value
        // A number that never stands still says less
        if (shown == null || abs(shown.delay - now.delay) > 8 || (shown.behind == null) != (now.behind == null) || abs((shown.behind ?: 0) - (now.behind ?: 0)) > 8 ||
            abs(shown.headphones - now.headphones) > 8) {
            LiveReceiverState.timing.value = now
            Log.i(TAG, "listening: heard ${now.delay} ms after it's sent (waits ${waits.roundToInt()}, output ${lag.roundToInt()} of which ${ownPart.roundToInt()} before it's taken), picture after ${due ?: "?"} ms, ${from.gaps} gaps, ${out.underruns} underruns")
        }
    }

    private companion object {
        const val TAG = "SoundBeam"
        /** What a packet takes over Wi-Fi when nothing holds it up (ms). */
        const val ON_THE_WAY = 3
    }
}

/** Keeps listening with the screen off. */
class LiveReceiverService : Service() {
    private var receiver: LiveReceiver? = null
    private var wifiLock: WifiManager.WifiLock? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var wakeLock: PowerManager.WakeLock? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            stopSelf()
            return START_NOT_STICKY
        }
        if (receiver != null) return START_STICKY
        startForeground(2, notification(), ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK)
        val wifi = applicationContext.getSystemService(Context.WIFI_SERVICE) as WifiManager
        @Suppress("DEPRECATION")
        wifiLock = wifi.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "soundbeam-live").apply { acquire() }
        multicastLock = wifi.createMulticastLock("soundbeam-live").apply { setReferenceCounted(false); acquire() }
        wakeLock = (getSystemService(Context.POWER_SERVICE) as PowerManager)
            .newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "soundbeam:live").apply { acquire(6 * 60 * 60 * 1000L) }
        try {
            Engine.init(applicationContext)
            receiver = LiveReceiver(Engine.phoneName).also { it.start() }
            LiveReceiverState.error.value = null
        } catch (e: Exception) {
            LiveReceiverState.error.value = "Couldn't start listening: ${e.message}"
            stopSelf()
        }
        return START_STICKY
    }

    override fun onDestroy() {
        receiver?.stop()
        receiver = null
        wifiLock?.let { if (it.isHeld) it.release() }
        multicastLock?.let { if (it.isHeld) it.release() }
        wakeLock?.let { if (it.isHeld) it.release() }
        LiveReceiverState.listening.value = false
        super.onDestroy()
    }

    private fun notification(): Notification {
        val nm = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        nm.createNotificationChannel(NotificationChannel("listen", "Listening", NotificationManager.IMPORTANCE_LOW))
        val open = PendingIntent.getActivity(this, 0, Intent(this, MainActivity::class.java), PendingIntent.FLAG_IMMUTABLE)
        val stop = PendingIntent.getService(
            this, 1, Intent(this, LiveReceiverService::class.java).setAction(ACTION_STOP), PendingIntent.FLAG_IMMUTABLE,
        )
        return Notification.Builder(this, "listen")
            .setSmallIcon(R.drawable.ic_stat)
            .setContentTitle("Listening with SoundBeam")
            .setContentText("Playing your friend's sound on this phone")
            .setContentIntent(open)
            .addAction(Notification.Action.Builder(null, "Stop", stop).build())
            .setOngoing(true)
            .build()
    }

    companion object {
        const val ACTION_STOP = "dev.soundbeam.live.STOP"
    }
}
