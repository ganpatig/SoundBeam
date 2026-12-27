package dev.soundbeam;

import android.app.Activity;
import android.content.Intent;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioTimestamp;
import android.media.AudioTrack;
import android.media.session.MediaSession;
import android.media.session.PlaybackState;
import android.os.Bundle;

/**
 * Another app that plays: a steady tone, at half of the highest level. In Java, since Kotlin's own library isn't in the test app.
 * "film": instead of the tone a click every second, 2 ms long. It says when they're heard, as a film's player finds out.
 * "asks": it asks for the volume keys while it's on screen, as YouTube, Spotify and most players do.
 */
public class OtherApp extends Activity {
    /** The tone that sounds now; 0: none. */
    private volatile int tone;
    private int tones;
    private boolean film;
    private MediaSession session;

    @Override protected void onCreate(Bundle b) {
        super.onCreate(b);
        session = new MediaSession(this, "OtherApp");
        session.setActive(true);
        take(getIntent());
    }

    @Override protected void onNewIntent(Intent i) { take(i); }

    private void take(Intent i) {
        setVolumeControlStream(i.getBooleanExtra("asks", false) ? AudioManager.STREAM_MUSIC : AudioManager.USE_DEFAULT_STREAM_TYPE);
        if (i.getBooleanExtra("close", false)) { finish(); return; }
        // Someone presses pause and play: that puts its session in front of the others. The sound starts afresh, since Android
        // freezes this app a few seconds after it left the screen, and it stayed silent when it came back.
        session.setPlaybackState(new PlaybackState.Builder().setState(PlaybackState.STATE_PAUSED, 0, 1f).build());
        if (tone != 0) { tone = 0; android.os.SystemClock.sleep(150); }
        film = i.getBooleanExtra("film", false);
        int mine = tone = ++tones;
        new Thread(() -> play(mine), "tone").start();
        session.setPlaybackState(new PlaybackState.Builder().setState(PlaybackState.STATE_PLAYING, 0, 1f).build());
    }

    private void play(int mine) {
        int rate = 48000;
        AudioTrack t = new AudioTrack.Builder()
            .setAudioAttributes(new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).setContentType(AudioAttributes.CONTENT_TYPE_MUSIC).build())
            .setAudioFormat(new AudioFormat.Builder().setSampleRate(rate).setEncoding(AudioFormat.ENCODING_PCM_16BIT).setChannelMask(AudioFormat.CHANNEL_OUT_STEREO).build())
            .setBufferSizeInBytes(rate / 5 * 4).build();
        t.play();
        short[] s = new short[960 * 2];
        double phase = 0;
        long at = 0;
        AudioTimestamp stamp = new AudioTimestamp();
        while (tone == mine) {
            for (int i = 0; i < s.length; i += 2) {
                s[i] = s[i + 1] = (short) (film && at++ % rate >= rate / 500 ? 0 : 16384 * Math.sin(phase));
                phase += 2 * Math.PI * 440 / rate;
            }
            if (t.write(s, 0, s.length) <= 0) android.os.SystemClock.sleep(10);
            if (film && at % rate < 960 && t.getTimestamp(stamp)) android.util.Log.i("OtherApp", "a click is heard at " + (stamp.nanoTime - stamp.framePosition * 1_000_000_000L / rate));
        }
        t.release();
    }

    @Override protected void onDestroy() {
        tone = 0;
        session.release();
        super.onDestroy();
    }
}
