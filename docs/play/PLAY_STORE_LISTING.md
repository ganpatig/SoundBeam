# Google Play listing – copy & paste sheet

Everything below is ready to paste into [Play Console](https://play.google.com/console). Files to upload are in this folder (`docs/play/`); the app bundle is built locally (see *Upload*).

---

## Store listing

**App name** (max 30): `SoundBeam: Audio to Speakers`

**Short description** (max 80):
`Your phone's sound on AirPlay, Chromecast, Sonos & more, with your volume keys.`

**Full description** (max 4000):

```
Play the sound of ANY app on the speakers you already have: music, podcasts, YouTube, movies, games.

SoundBeam works with AirPlay and AirPlay 2 (HomePod, Apple TV, Sonos, many speakers and TVs), Chromecast and Google Nest, Sonos, Denon and Marantz HEOS, smart TVs and receivers with DLNA, Music Assistant (AriaCast), and Fire TV or Android TV.

ONE LIST, ONE TAP
• This phone, your speakers, TVs and headphones are in one list. Tap one and it plays there.
• Tap the + to add another room while the music keeps playing.
• Tap "This phone" and the sound comes back.
• Choose from anywhere with the tile in Quick Settings.

YOUR VOLUME KEYS WORK THE SPEAKER
• Louder and quieter with the keys on your phone, with the screen off too.
• Several speakers keep their balance. Each one has its own slider.
• The speaker's own buttons and its app move the same slider.

MOVES BETWEEN YOUR PHONE AND YOUR PC
• Get the free SoundBeam for Windows and type its pair code once.
• Tap the speaker your PC plays on, and your phone takes over. And back.
• Bluetooth headphones follow you: whichever device starts playing gets them, and a call brings them to the phone.
• Headphones with a dual connection (multipoint) switch on their own. Others may need one tap in the Bluetooth settings, because apps from Google Play may not restart Bluetooth.

WATCH TOGETHER
• Two people, one movie, each with their own headphones. Made for flights and trips.
• Two headphones on one phone: SoundBeam opens Samsung Dual Audio or Android's Audio sharing for you.
• Or a friend's phone: the movie's sound goes straight to it, over Wi-Fi or your phone's hotspot. It says how well it fits the picture.

GREAT SOUND
• AirPlay speakers play in step by themselves. Different kinds are lined up by ear, with the microphone.
• Lossless to AirPlay and DLNA.
• Equalizer with ten bands and presets.
• Song titles and covers on speakers and TVs that can show them.

PRIVATE AND FREE
• No account, no server, no ads, no tracking. SoundBeam doesn't use the internet.
• The sound goes only to the speakers you tap, on your own network.
• What your devices tell each other is encrypted.
• Light on battery: nothing runs while nothing plays.
• Open source: github.com/ganpatig/SoundBeam

GOOD TO KNOW
• Needs Android 10 or newer.
• Android asks whether SoundBeam may record or cast the screen. That's how Android lets an app hear others. SoundBeam takes only the sound, never the picture.
• Some apps, mostly for films, don't let others hear them. Those stay silent.
• Speakers on Wi-Fi are half a second or more late, too much for movies. Headphones are better for those.

AirPlay, HomePod and Apple TV are trademarks of Apple Inc. Chromecast and Google Nest are trademarks of Google LLC. Sonos is a trademark of Sonos, Inc. HEOS is a trademark of D&M Holdings. Fire TV is a trademark of Amazon. SoundBeam is an independent app and is not affiliated with or endorsed by these companies.
```

**Graphics** (in this folder)
| Field | File |
|---|---|
| App icon (512×512) | `icon-512.png` |
| Feature graphic (1024×500) | `feature-graphic-1024x500.png` |
| Phone screenshots (2–8, upload in this order) | in `screenshots/`, drawn by `./gradlew :app:testDebugUnitTest --tests "*ScreenshotTest*" -Pplay`: `1-playing`, `4-other-devices`, `3-anywhere`, `8-together`, `5-settings`, `7-equalizer`, `2-dark`, `9-together-listening` |

**Category:** Music & Audio · **Tags:** Music, Audio, Casting
**Contact email:** your own email (Play shows it publicly – use one you're happy to share)
**Website:** `https://github.com/ganpatig/SoundBeam`
**Privacy policy URL:** `https://github.com/ganpatig/SoundBeam/blob/main/docs/PRIVACY.md`

---

## App content (Policy → App content)

**Privacy policy:** URL above.

**Ads:** No, my app does not contain ads.

**App access:** All functionality is available without special access (no login).

**Content rating questionnaire:** Category *All other app types* →
- Violence, sexuality, language, controlled substances, gambling: **No** to all
- Does the app allow users to interact or exchange content? **No** (audio only goes to the user's own devices on their local network)
- Does the app share the user's location? **No** · Digital purchases? **No**
→ Expected rating: Everyone / PEGI 3

**Target audience:** 13–15, 16–17 and 18+ (do **not** tick under-13 – that triggers the Families program).

**News app:** No · **Government app:** No · **Financial features:** none · **Health:** none

**Data safety** – recommended answers:
- *Does your app collect or share any of the required user data types?* **No.**
- Reason (for your own notes): SoundBeam has no servers or SDKs; nothing is sent to the developer or third parties. Audio and track info go only to devices the user picks on their own local network, at their request.
- *Is all user data encrypted in transit?* Answered only if you declared collection – skip.
- *Do you provide a way to request deletion?* Not applicable (no data collected; uninstalling removes everything).
- Phone and PC (1.0): your own devices tell each other their name, which headphones they have, which speakers they play on, and whether something plays or a call is on. That goes directly from one to the other on the local network or by Bluetooth, encrypted, and never over the internet. The relay on the internet that 0.8 and 0.9 could use is gone.

**Foreground service permissions** (Play asks because the app targets Android 14+):

1. `FOREGROUND_SERVICE_MEDIA_PROJECTION` – *Type: Media projection*
   > SoundBeam's core feature is playing the sound of other apps on the user's speakers. Android only allows this through AudioPlaybackCapture, which requires a MediaProjection. The service starts only when the user taps a speaker, shows a notification while it plays, captures audio only (never the screen image) and stops when the user taps "This phone" in the app or "Play on this phone" in the notification. The audio is sent only to speakers the user selected on their local network.

2. `FOREGROUND_SERVICE_MEDIA_PLAYBACK` – *Type: Media playback*
   > In "Watch together → I'm listening" mode, SoundBeam plays audio received from a friend's phone on this phone's headphones. It must keep playing with the screen off during a movie. Started and stopped by the user; shows a notification with a Stop button.

3. `FOREGROUND_SERVICE_CONNECTED_DEVICE` – *Tick: Other*
   > Optional, and off until the user types the pair code of their own Windows PC. The service then keeps this phone in touch with that PC over Wi-Fi or Bluetooth, so the user's Bluetooth headphones and speakers can move between the two. It must start at once and can't be paused: when the user plays something on the PC, or a call comes in on the phone, the devices have to hand over within about a second, with the screen off too. If the phone didn't answer, both would fight over the speaker, or the call's sound would stay on the PC. A notification shows it all the time, and "Leave" in the settings ends it.

   For the first two, tick *Media and content projection, streaming* and *Media playback*. Only *Other* asks for a text. Each ticked box needs the link to a video. One video shows all three: media projection from 0:06, media playback from 1:14, connected device from 2:08 (add `?t=6`, `?t=74`, `?t=128` to its YouTube link). Open the form from the release's review page ("Go to declaration"): opened from *App content*, it only knows the older test version.

**Notification access** (not a restricted permission, but explain it if asked):
> Optional. If the user turns it on, SoundBeam reads the title, artist and artwork of the playing app's media session to show them on speakers that support it. Nothing else from notifications is read or stored.

---

## Release

**Play App Signing:** Play Console will ask how to sign the app.
- *Recommended:* **Use your own key** ("Export and upload a key from Java keystore") so the Play version and the GitHub APKs are the same app and can update each other. Play gives you `pepk.jar` and an encryption key; the keystore is `C:\Dev\SoundBeam-release.jks`, alias `soundbeam` (password in `C:\Dev\SoundBeam-release.password.txt`).
- *Simplest:* let Google generate the key. Then people who installed a GitHub APK must uninstall it before installing from Play.

**Upload:** the signed bundle from `./gradlew bundleRelease -PplayAppId=com.Soundbeam` (package `com.Soundbeam`, targets Android 16 / API 36, signed with the upload key above).

**Testing requirement** (new personal developer accounts): publish to a **Closed testing** track first and keep **at least 12 testers opted in for 14 days in a row**, then apply for production access in Play Console.

**Release notes (en-US), 1.0.1:**
```
SoundBeam 1.0.1: Watch together is much closer to the picture. A friend's phone used to hear a movie up to half a second late. Now it waits only as long as its Wi-Fi needs, lines up with the picture when that waits for your own headphones, and says how well it fits.
Also fixed: the app could close when a speaker got a new address, a speaker could stay silent after quick changes, and a wrong warning about a clock.
Update SoundBeam on your PC as well.
```

**Release notes (en-US), 1.0.0:**
```
SoundBeam 1.0 is new from the ground up. One list: tap a speaker and it plays there. Your volume keys work the speaker, with the screen off too. Speakers and headphones move between your phone and your Windows PC with a tap. No internet, no account, less battery. Update SoundBeam on your PC as well: 1.0 doesn't talk to older versions.
```

**Release notes (en-US), first release:**
```
First Play release: play any app's sound on AirPlay, Chromecast, Sonos, HEOS, DLNA speakers and Fire TV; multi-room; Watch Together with two headphones or a friend's phone; 10-band equalizer.
```
