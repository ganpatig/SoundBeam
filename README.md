# SoundBeam

<p align="center"><img src="docs/soundbeam.png" width="760" alt="SoundBeam on a phone and on a PC: one list of everything that can play, each speaker with its own volume"></p>

What AirPlay and AirPods do between Apple devices, for **Android and Windows**.

* **Play anything anywhere.** Whatever your phone or PC plays (Spotify, YouTube, a browser, a game…) comes out of the speakers you already have: AirPlay, Chromecast, Sonos, HEOS, DLNA, a TV. One tap, in one room or in several.
* **Your volume keys work the speaker.** On the PC's keyboard, and on the phone with its screen on or off.
* **Speakers and headphones move between your devices.** Tap the speaker your phone plays on, and your PC takes over. Bluetooth headphones go to whichever device starts playing.
* **Nobody is in between.** No account, no server, no ads, no tracking. SoundBeam never uses the internet.

Free and open source. No root, no driver.

> **Status: 1.0, new from the ground up.** Every part is tested automatically: with the real phone app on Android 15 and 17, the PC's real code, and pretend speakers that answer, drop out and get taken over like real ones. Of real speakers, only few have been tried so far: a Sonos Move 2 and an LG TV, both over AirPlay. If yours misbehaves, please [say so](https://github.com/ganpatig/SoundBeam/issues), with the log.

## Download

**[Download the latest version →](https://github.com/ganpatig/SoundBeam/releases/latest)**

Under **Assets**:

* **`SoundBeam-x.y.z.apk`**: the phone app, for Android 10 or newer. Open it on the phone to install it; the first time, Android asks whether your browser may install apps.
* **`SoundBeam-Windows-x.y.z.zip`**: the PC app, for Windows 10 (version 2004) or newer. Unzip it and run `SoundBeam.exe`. It needs the [.NET Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 10 or newer.
* **`SoundBeam-Receiver-x.y.z.apk`**: makes a **Fire TV or Android TV** a speaker. Only needed for those.

Use the same version on the phone and the PC: 1.0 speaks a new, encrypted language that older versions don't understand.

## Using it

There is one list, the same on both devices: this device, your speakers and TVs, your headphones.

| Do this | and this happens |
|---|---|
| **Tap a speaker** | It plays there. If your other device was playing on it, it moves here. |
| **Tap its +** | It joins the ones that play already. |
| **Press a volume key** | The speaker gets louder or quieter; several keep their balance. |
| **Drag its bar** | Only that one changes. This also works for a speaker your other device, or someone else, plays on. |
| **Tap "This phone" or "This PC"** | The sound comes back. |

There's no Play button in SoundBeam: play your music where you always do.

**On the PC**, click SoundBeam's icon in the corner of the taskbar. If speakers stay silent, let SoundBeam through the firewall when it asks; the rule covers your own network only.

**On the phone**, open the app, or put its tile in Quick Settings and choose from anywhere. The first time you pick a speaker, Android asks whether SoundBeam may record or cast the screen. That's Android's only way to let an app hear others; SoundBeam takes the sound and never the picture. In the settings is a command that answers this question for good.

**To connect the two**, open the settings on the PC, and type its pair code on the phone. That's all; there's nothing to sign up for.

| **Phone:** playing in two rooms | Dark | From anywhere |
|---|---|---|
| <img src="docs/screenshots/1-playing.png" width="240"> | <img src="docs/screenshots/2-dark.png" width="240"> | <img src="docs/screenshots/3-anywhere.png" width="240"> |
| **Speakers on other devices** | **Settings** | **Equalizer** |
| <img src="docs/screenshots/4-other-devices.png" width="240"> | <img src="docs/screenshots/5-settings.png" width="240"> | <img src="docs/screenshots/7-equalizer.png" width="240"> |

| **PC:** the list | Dark | A volume key was pressed |
|---|---|---|
| <img src="docs/screenshots/windows-light.png" width="280"> | <img src="docs/screenshots/windows-dark.png" width="280"> | <img src="docs/screenshots/windows-volume.png" width="220"> |

## Headphones follow you

Bluetooth headphones you wear go to the device that starts playing. A call always comes first. Loudspeakers never move by themselves, only when you tap them.

* Headphones that hold two connections at once (*dual connection*, *multipoint*, often a switch in their own app) change over in about a second. For others, one device lets go and the other connects, which takes 2 to 5 seconds.
* Pair the headphones with each device once, in the normal Bluetooth settings.
* Your devices talk over your Wi-Fi, and with short Bluetooth messages where there is none.
* **GitHub or Google Play:** to make headphones with a single connection let go, a phone has to switch its Bluetooth off and on. The version from GitHub may do that. Apps from Google Play may not, so there you disconnect such headphones yourself.
* iPhones and iPads can't take part: iOS doesn't let apps move Bluetooth connections.

## Watch together

Two people, one movie, each with their own headphones, on a plane, a train or the sofa. Tap the two people at the top of the phone app:

1. **Two headphones on one phone:** Samsung's *Dual Audio* or Android's *Audio sharing*. The phone does it without any delay; SoundBeam finds out which one you have and opens it.
2. **Your friend's phone:** SoundBeam sends the sound straight to it, over Wi-Fi or your phone's hotspot. This works with a film on the PC too: a phone that listens shows up in the PC's list.

The phone that listens says how well it fits the picture. How well depends mostly on the headphones:

| Your friend listens with | You listen with | |
|---|---|---|
| Wired headphones, or the phone's speaker | anything | in step with a film on the PC |
| Bluetooth headphones | Bluetooth headphones | in step: the picture waits for yours, and SoundBeam lines your friend's phone up with it |
| Bluetooth headphones | speakers or wired headphones | late, by what the headphones take: 0.1 to 0.3 seconds. No app can change that, since the picture doesn't wait for them |

With a film on a phone, add 0.1 seconds to each: Android hands other apps' sound on that slowly. Two headphones on that one phone (1) fit better then.

This sound isn't encrypted: on a Wi-Fi you share with strangers, someone with the right tools could listen in. Your own hotspot is private.

## What it plays on

| | How | Tried on real ones |
|---|---|---|
| **AirPlay 2**: HomePod, Apple TV, Sonos, many speakers, TVs and receivers | encrypted; several in step | LG TV |
| **AirPlay 1**: AirPort Express, older speakers and receivers | lossless | Sonos Move 2 |
| **Chromecast, Google Nest** | AAC | not yet |
| **Sonos** without AirPlay | AAC | not yet |
| **HEOS** (Denon, Marantz) | AAC | not yet |
| **DLNA** TVs and receivers | lossless | not yet |
| **Music Assistant** (AriaCast) | lossless | not yet |
| **Fire TV, Android TV** with SoundBeam Receiver | lossless | not yet |

Speakers of different kinds can play together. *Play in step* in the settings lines them up by ear, with a few chirps and the microphone. Speakers that drop out come back by themselves; when all are gone, your music pauses, and carries on if they're back within half a minute.

Also in the settings: an equalizer, the delay and the kind of connection of each speaker, a link to listen in a browser, and recording to a WAV file.

## What it can't do

* **Some apps stay silent.** Android lets apps forbid that others hear them; mostly those that show films do.
* **Speakers are late.** They keep half a second or more in reserve so the music doesn't stutter. For films, headphones are better, and *Watch together* for two.
* **Your speakers don't show up in Windows' own list of sound devices.** That takes a driver signed by Microsoft. SoundBeam's list is its own icon next to the clock.
* **While SoundBeam plays on a speaker, the phone itself is silent.** A few apps pause then, like Spotify's free version during ads; the settings have a switch for that.
* **Holding a volume key with the phone's screen off** moves one step on Android 15. Newer versions go on.

## Privacy and security

* Your devices find each other on your own network and talk to each other directly. Everything they say is encrypted (AES-256-GCM) with keys made from the pair code. There's no server, so there's nobody to ask for your data.
* The sound goes to the speakers you tap, and nowhere else. AirPlay 2 encrypts it. The other kinds don't offer that; their stream has a secret address that is new every time.
* Android's permissions are asked for when they're needed, and each is optional except the one to hear other apps. Location is only for Android 10 and 11, which don't allow Bluetooth messages without it.
* The [privacy policy](docs/PRIVACY.md) has the details.

## Battery

Nothing runs on a timer while nothing plays. On a PC, a program that keeps its sound open has its level looked at once a second. SoundBeam looks for speakers while its list is open, and listens for your other devices only while it holds something they may want.

## How it works

```
 other apps ──► captured sound ──► equalizer ──┬──► AirPlay       (one clock for all of them)
                                               ├──► Chromecast, Sonos, HEOS, DLNA   (each fetches a stream)
                                               └──► TV app, a friend's phone        (sent directly)

 volume keys, sliders ──► one volume per speaker ◄── the speaker's own buttons, its app, your other devices

 phone ◄──────── encrypted: Wi-Fi, or short Bluetooth messages ────────► PC
```

[docs/DESIGN.md](docs/DESIGN.md) explains the plan behind it: the rules both apps follow, how the volume keys reach a speaker without a driver, and why there is no account.

## Build

**Phone and TV app:** JDK 17 and the Android SDK (API 36).

```bash
./gradlew assembleDebug testDebugUnitTest
```

The APKs land in `app/build/outputs/apk/debug/` and `receiver/build/outputs/apk/debug/`. The version for Google Play is `./gradlew bundleRelease -PplayAppId=com.Soundbeam`; it targets API 36, the one for GitHub 32 (see *Headphones follow you*).

**PC app** (WPF, .NET 10):

```bash
dotnet test windows-tests -c Release
dotnet publish windows -c Release -r win-x64 -o dist/SoundBeam-Windows
```

`SoundBeam.exe --speakers-scan out.txt` lists the speakers it finds without playing anything. `SoundBeam.exe --demo-window <folder>` draws every window with made-up devices. GitHub Actions builds and tests everything on each push (`.github/workflows/build.yml`).

## Clean-room statement

SoundBeam is an independent implementation written from public documentation: the UPnP/DLNA specs, the HEOS CLI spec, the AriaCast protocol spec, the Google Cast v2 wire format, the Android `AudioPlaybackCapture` docs, protocol behaviour documented by open-source projects (owntone, shairport-sync, airplay2-receiver - read for protocol facts only, no code copied) and the feature list on the AirMusic website. It contains no code, assets, or text from AirMusic or any decompiled app, and is not affiliated with it. "AirPlay", "Sonos", "Chromecast", "DLNA" etc. are trademarks of their owners and are used only to describe compatibility.

## Contributing

Each kind of speaker is a small part of its own (`app/src/main/java/dev/soundbeam/outputs`, `windows/Speakers/Streaming`), which makes a new one a good first contribution. Please open an issue first, so nobody does the same work twice.

## License

MIT, see [LICENSE](LICENSE).
