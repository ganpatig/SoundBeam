package dev.soundbeam.core

import android.util.Log
import dev.soundbeam.audio.WavFileSink
import java.io.File
import java.io.IOException
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale

/**
 * What else can use this phone's sound besides speakers: a browser that listens through a link, and a recording. Both only
 * need the sound that's captured anyway, and both end with it.
 */
class Extras(private val speakers: SpeakerEngine, private val folder: () -> File) {
    /** A link for a browser or VLC on this network. It's a new one every time. */
    @Volatile var listening = false
        private set
    @Volatile private var wantsRecording = false
    @Volatile private var file: WavFileSink? = null
    private var had = false

    init {
        speakers.others = { listening || wantsRecording }
        speakers.tap = { bytes, len -> file?.write(bytes, len) }
    }

    val urls: List<String> get() = if (listening) speakers.currentSession()?.let { s -> runCatching { listOf(s.wavUrl, s.aacUrl) }.getOrNull() }.orEmpty() else emptyList()
    val recording: File? get() = file?.file

    fun setListen(on: Boolean) {
        listening = on
        if (on) speakers.needSound() else speakers.stopIfIdle()
        speakers.changed()
    }

    fun toggleRecording() {
        if (wantsRecording) {
            wantsRecording = false
            finish()
            speakers.stopIfIdle()
        } else {
            wantsRecording = true
            speakers.needSound()
        }
        speakers.changed()
    }

    /** The sound began or ended. */
    @Synchronized fun check() {
        val has = speakers.currentSession() != null
        if (has && wantsRecording && file == null) begin()
        if (had && !has || !has && !speakers.asking) {
            listening = false
            wantsRecording = false
            finish()
        }
        had = has
    }

    private fun begin() {
        try {
            val dir = folder().also { it.mkdirs() }
            file = WavFileSink(File(dir, "soundbeam-${SimpleDateFormat("yyyyMMdd-HHmmss", Locale.US).format(Date())}.wav"))
        } catch (e: IOException) {
            wantsRecording = false
            speakers.notice = "Couldn't record: ${e.message}"
        }
    }

    @Synchronized private fun finish() {
        val f = file ?: return
        file = null
        runCatching { f.stop() }.onFailure { Log.w("SoundBeam", "recording", it) }
        speakers.notice = "Recorded to ${f.file.name}"
    }
}
