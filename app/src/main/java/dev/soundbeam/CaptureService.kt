package dev.soundbeam

import android.annotation.SuppressLint
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.ServiceInfo
import android.media.AudioAttributes
import android.media.AudioFormat
import android.media.AudioManager
import android.media.AudioPlaybackCaptureConfiguration
import android.media.AudioRecord
import android.media.AudioTimestamp
import android.media.projection.MediaProjection
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Handler
import android.os.IBinder
import android.os.Looper
import android.os.SystemClock
import android.util.Log
import dev.soundbeam.audio.CHANNELS
import dev.soundbeam.audio.SAMPLE_RATE
import dev.soundbeam.net.LanWatcher
import dev.soundbeam.sync.AutoSync
import java.nio.ByteBuffer
import java.nio.ByteOrder
import kotlin.math.roundToInt

/**
 * Hears what this phone plays (Android's playback capture) and hands it to the speakers. It runs from the moment Android
 * allowed it until nothing needs the sound any more; what it's used for is up to [dev.soundbeam.core.SpeakerEngine].
 */
class CaptureService : Service() {
    private val main = Handler(Looper.getMainLooper())
    private var projection: MediaProjection? = null
    private var record: AudioRecord? = null
    private var thread: Thread? = null
    @Volatile private var running = false
    private var lan: LanWatcher? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        when (intent?.action) {
            START -> start(intent)
            STOP -> Engine.speakers.playHere() // the notification's button
            else -> if (!running) stopSelf() // Android had ended the app, and started this again: see onCreate
        }
        return START_STICKY
    }

    override fun onCreate() {
        super.onCreate()
        Engine.init(applicationContext) // if the app was ended while it played, this gives the phone its volume back
        instance = this
    }

    override fun onDestroy() {
        instance = null
        shutdown()
        super.onDestroy()
    }

    @SuppressLint("MissingPermission") // asked for before Android's question, see Screen
    private fun start(intent: Intent) {
        if (running) return
        StatusNote.show(this, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION)
        try {
            val data = (if (Build.VERSION.SDK_INT >= 33) intent.getParcelableExtra(DATA, Intent::class.java) else @Suppress("DEPRECATION") intent.getParcelableExtra(DATA))
                ?: throw IllegalStateException("Android didn't allow it")
            val p = getSystemService(MediaProjectionManager::class.java).getMediaProjection(intent.getIntExtra(CODE, 0), data) ?: throw IllegalStateException("Android didn't allow it")
            projection = p
            p.registerCallback(object : MediaProjection.Callback() {
                override fun onStop() {
                    // Ended by Android or its own button ("Stop sharing"), not by SoundBeam
                    if (running) Engine.speakers.stop("Android ended the sound for SoundBeam. Choose a speaker to play on it again.")
                }
            }, main)
            val rec = AudioRecord.Builder()
                .setAudioFormat(AudioFormat.Builder().setEncoding(AudioFormat.ENCODING_PCM_16BIT).setSampleRate(SAMPLE_RATE).setChannelMask(AudioFormat.CHANNEL_IN_STEREO).build())
                .setBufferSizeInBytes(maxOf(AudioRecord.getMinBufferSize(SAMPLE_RATE, AudioFormat.CHANNEL_IN_STEREO, AudioFormat.ENCODING_PCM_16BIT), 16_384) * 2)
                .setAudioPlaybackCaptureConfig(
                    AudioPlaybackCaptureConfiguration.Builder(p).addMatchingUsage(AudioAttributes.USAGE_MEDIA).addMatchingUsage(AudioAttributes.USAGE_GAME)
                        .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN).build(),
                ).build()
            record = rec
            rec.startRecording()
            running = true
            // Speakers on a network that's gone are gone at once, and reconnect as soon as it's back
            lan = LanWatcher(this, Engine.speakers::networkChanged).also { it.start() }
            Engine.speakers.soundReady()
            thread = Thread({ hear(rec) }, "soundbeam-capture").also { it.priority = Thread.MAX_PRIORITY; it.start() }
        } catch (e: Exception) {
            Log.w("SoundBeam", "capture", e)
            Engine.speakers.soundRefused("SoundBeam can't hear this phone's sound: ${e.message}")
            shutdown()
        }
    }

    private fun hear(rec: AudioRecord) {
        // A friend's phone gets every 6 ms as it comes. Speakers have a buffer anyway: a quarter of the wake-ups will do.
        val shorts = ShortArray(1024 * CHANNELS)
        val bytes = ByteArray(shorts.size * 2)
        val out = ByteBuffer.wrap(bytes).order(ByteOrder.LITTLE_ENDIAN).asShortBuffer()
        var heardAt = SystemClock.elapsedRealtime()
        val stamp = AudioTimestamp()
        val ages = ArrayDeque<Double>()
        var frames = 0L
        var askedAt = 0L
        while (running) {
            val n = rec.read(shorts, 0, if (Engine.speakers.hurry) 256 * CHANNELS else shorts.size)
            if (n < 0) break
            if (n == 0) continue
            val t = SystemClock.elapsedRealtime()
            frames += n / CHANNELS
            if (t - askedAt > 500 && Engine.speakers.hurry && rec.getTimestamp(stamp, AudioTimestamp.TIMEBASE_MONOTONIC) == AudioRecord.SUCCESS) {
                askedAt = t
                if (ages.size == 9) ages.removeFirst()
                ages += (System.nanoTime() - stamp.nanoTime) / 1e6 - (frames - stamp.framePosition) * 1000.0 / SAMPLE_RATE
                age = ages.sorted()[ages.size / 2].coerceIn(0.0, 300.0)
            }
            if (!AutoSync.inject(shorts, n)) {
                if (!silent(shorts, n)) heardAt = t
                else if (t - heardAt > SILENT_FOR) {
                    heardAt = t
                    // Nothing has played for long: the connection would only cost battery. Like AirPlay on an iPhone, it ends by itself.
                    if (!getSystemService(AudioManager::class.java).isMusicActive) main.post { Engine.speakers.stop("Nothing played for 15 minutes, so the speakers were let go.") }
                }
                Engine.equalizer.process(shorts, n)
            }
            out.clear()
            out.put(shorts, 0, n)
            runCatching { Engine.speakers.write(shorts, n, bytes) }
        }
        if (running) main.post { Engine.speakers.stop("Android ended the sound for SoundBeam. Choose a speaker to play on it again.") }
    }

    private fun silent(pcm: ShortArray, n: Int): Boolean {
        for (i in 0 until n) if (pcm[i] != 0.toShort()) return false
        return true
    }

    @Synchronized private fun shutdown() {
        running = false
        lan?.stop()
        lan = null
        thread?.let { runCatching { it.join(1500) } }
        thread = null
        record?.let { runCatching { it.stop() }; it.release() }
        record = null
        projection?.let { p -> runCatching { p.stop() } }
        projection = null
        StatusNote.hide(this)
        stopSelf()
    }

    companion object {
        private const val START = "dev.soundbeam.START"
        const val STOP = "dev.soundbeam.STOP"
        private const val CODE = "code"
        private const val DATA = "data"
        private const val SILENT_FOR = 15 * 60_000L

        /** How old the sound is that's handed on, since it came to the end of Android's capture (ms). It says so itself. */
        @Volatile private var age = 64.0

        /**
         * How long after Android took a player's sound SoundBeam gets it (ms). It's copied into a reserve first: two rounds of
         * the capture's own mixer (1024 frames each) and one of the player's, which takes [step] ms at a time. That's the middle:
         * by chance it's up to a round more or less, anew for each film that starts, and no app can see how much.
         */
        fun lag(step: Double) = (age + 2 * 1024 * 1000.0 / SAMPLE_RATE + step).roundToInt()

        @Volatile private var instance: CaptureService? = null

        /** Android allowed it: [data] is its answer. Starts hearing, and [dev.soundbeam.core.SpeakerEngine.soundReady] follows. */
        fun begin(c: Context, code: Int, data: Intent) {
            c.startForegroundService(Intent(c, CaptureService::class.java).setAction(START).putExtra(CODE, code).putExtra(DATA, data))
        }

        /** Nothing needs the sound any more. Returns at once. */
        fun end() { instance?.let { s -> s.main.post { s.shutdown() } } }
    }
}
