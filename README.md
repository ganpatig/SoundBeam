# SoundBeam

<p align="center"><img src="docs/demo.gif" width="320" alt="SoundBeam demo"></p>

Free, open-source Android app that streams **whatever your phone is playing** (Spotify, YouTube Music, a browser, a game…) to speakers and receivers on your Wi-Fi, and lets your **Bluetooth headphones follow you** between your phone and your PC, like AirPods. No account, no ads, no subscription, no root.

> **Status: alpha (v0.8).** Everything compiles and the protocol primitives are verified by unit tests (SRP-6a against pysrp, ALAC decoded bit-identically by ffmpeg, bplist/TLV8 round-trips), but most back-ends have **not yet been tried on real speakers**. Bug reports with logs are very welcome.

## ⬇️ Download

**[Download the latest version →](https://github.com/ganpatig/SoundBeam/releases/latest)**

On that page, under **Assets**, tap:

* **`SoundBeam-x.y.z.apk`** – the phone app (Android 10 or newer). This is the one most people want.
* **`SoundBeam-Receiver-x.y.z.apk`** – optional, install on a **Fire TV / Android TV** to use it as a speaker.
* **`SoundBeam-Windows-x.y.z.zip`** – optional, for your **Windows PC**: plays your PC's sound on the same speakers, and your headphones follow you between it and your phone (see below).

Open the downloaded file on your phone to install it (Android will ask you to allow installs from your browser or file manager the first time).

## Screenshots

| Pick your speakers | Playing in two rooms | Speaker settings |
|---|---|---|
| <img src="docs/screenshots/1-welcome.png" width="240"> | <img src="docs/screenshots/2-playing.png" width="240"> | <img src="docs/screenshots/3-speaker-settings.png" width="240"> |
| **Sound (equalizer)** | **Extras & help** | **Dark mode** |
| <img src="docs/screenshots/4-sound.png" width="240"> | <img src="docs/screenshots/5-more.png" width="240"> | <img src="docs/screenshots/6-dark.png" width="240"> |
| **Watch together** | **Listening on a friend's phone** | **Headphones follow you** |
| <img src="docs/screenshots/7-together.png" width="240"> | <img src="docs/screenshots/8-together-listening.png" width="240"> | <img src="docs/screenshots/10-headphones.png" width="240"> |

**On Windows**

| The SoundBeam window | The taskbar pop-up |
|---|---|
| <img src="docs/screenshots/windows-window.png" width="480"> | <img src="docs/screenshots/windows-popup.png" width="200"> |

## Is SoundBeam for you?

**Yes, if you** have AirPlay, Chromecast, Sonos, HEOS or DLNA speakers (or a smart TV / Fire TV) and an Android phone, and want to play sound from *any* app on them – including apps that can't cast by themselves – in one room or several at once. Free, no account, no ads.

**Probably not, if you** only use Bluetooth speakers (Android already does that), need perfect lip-sync for video (network speakers add a short delay), or only use one app that already casts to your speaker (like Spotify Connect).

## Watch together

Two people, one movie, each with their own headphones – on a plane, train or sofa. The **Together** tab picks the lowest-delay way your phones support:

1. **Two headphones on one phone** – Samsung *Dual Audio* or Android *Audio sharing* (LE Audio). The phone does it itself with no extra delay; SoundBeam detects which one you have and opens the right screen in one tap.
2. **Your friend's phone** – works on any Android phone with any headphones. SoundBeam streams the movie's sound to your friend's phone with **SoundBeam Live**, a tiny UDP protocol made for this: raw audio in ~6 ms packets and a self-adjusting ~40 ms buffer (AirPlay, Chromecast and DLNA buffer whole seconds). Works over Wi-Fi or your phone's hotspot.

## Headphones follow you

Like AirPods between an iPhone and a Mac, for **any** Bluetooth headphones (or a Bluetooth speaker), between your Android phone and your Windows PCs. Press play on another device and the headphones move there; a call on the phone brings them to the phone. Headphones with *dual connection* (multipoint, often a switch in their own app) stay connected to both devices and switch in about a second; others are handed over: one device lets go, the other connects (2–5 s).

1. On your PC, unzip `SoundBeam-Windows-x.y.z.zip` and run `SoundBeam.exe` (it needs the [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 10 or newer). It sits in the taskbar corner; click it, then the gear, and the **Headphones** page shows a pair code.
2. On the phone, open the **Headset** tab and type that code. Pair your headphones with each device once, in normal Bluetooth settings.

Your devices reach each other over Bluetooth LE first (short signed advertisements, the way Apple's Continuity works), with the same Wi-Fi (UDP 47810) and an end-to-end encrypted internet relay ([ntfy](https://ntfy.sh)) as backups; every message is signed with the pair code. It's built to be light on battery: nothing runs until you set it up, scanning is low-power while the screen is off and nothing plays, the internet relay rests while the phone is idle on mobile data, everything speeds up only around a switch, and the sound you stream to speakers never pulls the headphones over.

* **GitHub vs Google Play:** the GitHub APK may restart Bluetooth, which is how a phone makes headphones that connect to one device at a time let go. Apps on Google Play may not, so the Play version moves multipoint headphones by itself and asks you to disconnect the others in Bluetooth settings.
* **Coming from BlueHop?** SoundBeam replaces it. The Windows app takes over BlueHop's settings and its place in the taskbar by itself. On the phone, uninstall BlueHop (SoundBeam offers to) and type your pair code once.
* iPhone and iPad can't take part: iOS gives apps no control over Bluetooth connections.

## Your PC's sound on speakers

The Windows app plays whatever your PC plays on the same speakers as the phone: AirPlay 1 and 2, Chromecast, Sonos, HEOS, DLNA, AriaCast, a TV with SoundBeam Receiver, and a friend's phone, several at once. Click its icon in the taskbar corner, pick **Speakers**, switch speakers on and press **Play**.

* Each speaker has its own volume. Windows' volume keys move them all together, and the PC itself goes quiet while they play (an option on the **Speakers** page turns that off).
* The song, artist and cover show on speakers and TVs that can show them, from any app in Windows' media controls.
* Speakers that drop out reconnect by themselves. While all of them are gone your music pauses, as on the phone.
* In the window, the arrow next to a speaker sets its delay and connection type, the **Sound** page has the equalizer and the AirPlay buffer, and an option gives a link to listen in a browser or VLC. The record button saves what plays to `Music\SoundBeam` as WAV.
* Speakers fetch the sound from the PC, so let SoundBeam through the firewall when its **Settings** page asks (local network only).
* Not on Windows yet: automatic sync with the microphone. Set each speaker's delay by ear instead.

## What it does

| Feature | Status |
|---|---|
| System-audio capture of other apps (Android 10+) | ✅ |
| **AirPlay 2** (HomePod incl. stereo pairs, AirPlay 2 speakers, Roku, Sonos AP2): transient pairing, PIN pairing for Apple TV, encrypted control + audio | ✅ written, unit-tested, not yet tried on hardware |
| **AirPlay 1 / RAOP** (AirPort Express, older receivers), lossless ALAC | ✅ written, ALAC verified with ffmpeg |
| AirPlay multiroom sync (shared RTP/NTP timeline) | ✅ |
| **Chromecast / Google Cast** (Cast v2, Default Media Receiver, AAC live stream) | ✅ written, not yet tried on hardware |
| **Sonos** (UPnP radio stream + ICY titles) | ✅ written, not yet tried on hardware |
| **HEOS** (Denon/Marantz, HEOS CLI `play_stream`) | ✅ written, not yet tried on hardware |
| **DLNA / UPnP** renderers (WAV) | ✅ |
| **AriaCast** (Music Assistant AriaCast Receiver, AriaCast servers) | ✅ written per the published spec |
| **Fire TV / Android TV** via the bundled **SoundBeam Receiver** app (AriaCast receiver, TV launcher, starts on boot) | ✅ written, not yet tried on hardware |
| **Automatic sync**: one tap plays test chirps on each speaker, listens with the phone microphone and lines up every speaker type | ✅ |
| **Stays connected like AirPlay**: speakers that drop out (Wi-Fi lost, out of range, restarted) reconnect by themselves; if every speaker is gone the music pauses, carries on when they are back within 30 s, and SoundBeam stops by itself after 5 minutes | ✅ tested in a simulated session, not yet on hardware |
| Add/remove receivers while playing, per-receiver volume/mute and sync delay, AirPlay latency setting | ✅ |
| Cover art & metadata (notification access): AirPlay DMAP/artwork/progress, Cast/DLNA at start, Sonos/VLC via ICY, AriaCast live | ✅ |
| HTTP stream (`/stream.wav`, `/stream.aac`), save to WAV, 10-band EQ | ✅ |
| **Windows**: the PC's sound on all of the above, Windows' volume keys, song info, reconnecting, EQ, recording | ✅ written, unit-tested, not yet tried on hardware |

Not every app allows its audio to be captured: apps that opt out of Android's playback capture (or play DRM-protected audio) come through silent. That is an Android restriction and applies to any app using this API.

## How it works

```
 other apps ──► AudioPlaybackCapture ──► 10-band EQ ──┬─► HttpStreamServer ──► DLNA renderers (via SetAVTransportURI + Play)
                (CaptureService)                       │                  └─► VLC / any HTTP client
                                                       └─► WavFileSink
```

* `CaptureService`: foreground service, owns the `MediaProjection` + `AudioRecord`, 44.1 kHz stereo 16-bit.
* `audio/Equalizer`: RBJ peaking biquads (31 Hz – 16 kHz), software, applies to every output.
* `net/Dlna.kt`: SSDP multicast discovery, device-description parsing, minimal UPnP SOAP client.
* `net/HttpStreamServer`: endless-WAV HTTP server with a bounded per-client queue (slow clients drop audio rather than stalling the capture).

DLNA renderers buffer several seconds, so expect a few seconds of latency. Mixed receivers will not be sample-synchronised.

## Build

Requires JDK 17 and the Android SDK (API 35). Two APKs are built: `app` (the sender, Android 10+) and `receiver` (SoundBeam Receiver for Fire TV / Android TV, Android 5.1+).

```bash
./gradlew assembleDebug testDebugUnitTest
```

APKs land in `app/build/outputs/apk/debug/` and `receiver/build/outputs/apk/debug/`. The Google Play build is `./gradlew bundleRelease -PplayAppId=com.Soundbeam` (it targets API 36; the GitHub build targets 32, see *Headphones follow you*).

The Windows app (WPF, .NET 10) is in `windows/`: `dotnet publish windows -c Release -r win-x64 -o dist/SoundBeam-Windows`. `dotnet test windows-tests` runs its tests. `SoundBeam.exe --list | --connect <name|MAC> | --disconnect <name|MAC>` tests the Bluetooth control from a console, `SoundBeam.exe --speakers-scan out.txt` lists the speakers it finds without playing anything, and `SoundBeam.exe --demo-window <folder>` saves pictures of every page with made-up devices. GitHub Actions builds it on every push (see `.github/workflows/build.yml`).

## Using it

1. Open SoundBeam – it finds the speakers on your Wi-Fi automatically.
2. Tap the speakers you want (each speaker shows up once, even if it supports several connection types).
3. Press **Play** and accept Android's prompt (Android calls it screen recording; SoundBeam only uses the sound).
4. Play music, podcasts or videos in any app.

Each speaker card has its own volume slider. Tap **⋮** on a speaker to change how it connects or to line it up with other speakers. The **Sound** tab has an equalizer; **More** has song-title display, latency, a browser/VLC link, recording and help.

## Clean-room statement

SoundBeam is an independent implementation written from public documentation: the UPnP/DLNA specs, the HEOS CLI spec, the AriaCast protocol spec, the Google Cast v2 wire format, the Android `AudioPlaybackCapture` docs, protocol behaviour documented by open-source projects (owntone, shairport-sync, airplay2-receiver - read for protocol facts only, no code copied) and the feature list on the AirMusic website. It contains no code, assets, or text from AirMusic or any decompiled app, and is not affiliated with it. "AirPlay", "Sonos", "Chromecast", "DLNA" etc. are trademarks of their owners and are used only to describe compatibility.

## Contributing

Protocol back-ends are small, self-contained "sinks"/controllers, which makes new ones a good first contribution (AirPlay RAOP, Cast v2, Sonos UPnP extensions, AriaCast). Open an issue first so work isn't duplicated.

## License

MIT, see [LICENSE](LICENSE).
