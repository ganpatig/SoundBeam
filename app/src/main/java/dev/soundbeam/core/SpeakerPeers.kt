package dev.soundbeam.core

/** A paired device that plays on a speaker, and the volume it has there. */
data class PeerSpeaker(val peerId: String, val peerName: String, val volume: Int)

/** A speaker a device plays on, as it tells the others. [ids] are the same on every device. */
data class SpeakerHere(val ids: List<String>, val name: String, val volume: Int)

/** Your other devices with SoundBeam (paired with the same code), as far as speakers go. */
interface SpeakerPeers {
    /** The device that plays on the speaker with one of these ids right now. */
    fun playingOn(ids: Collection<String>): PeerSpeaker?
    fun setVolume(peerId: String, ids: Collection<String>, volume: Int)

    /** Asks the device to stop playing there. Returns when the speaker is free; false if it didn't answer in time. */
    suspend fun letGo(peerId: String, ids: Collection<String>): Boolean

    /** The speakers this phone plays on (or the volume of one) changed: tell the others. */
    fun speakersChanged()
}
