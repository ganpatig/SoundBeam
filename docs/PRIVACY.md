# SoundBeam Privacy Policy

_Last updated: 7 December 2026_

SoundBeam is a free, open-source Android app (with a companion Windows app) that plays the sound of other apps on speakers, TVs and phones on your local network, and moves your Bluetooth headphones between your own devices. This policy explains what data the app touches and what it does with it. The short version: **SoundBeam has no servers, no accounts, no ads and no analytics. Nothing leaves your home network unless you send it there.** The one exception is optional: if you set up headphone switching, your own devices can reach each other through a public relay, with messages end-to-end encrypted so that only your devices can read them.

## Who we are

SoundBeam is an open-source project published at <https://github.com/ganpatig/SoundBeam>. Questions about this policy: open an issue at <https://github.com/ganpatig/SoundBeam/issues>.

## What SoundBeam accesses and why

| What | Why | Where it goes |
|---|---|---|
| **Sound played by other apps** (Android's audio playback capture, which uses the microphone/"record audio" and screen-capture permissions) | To play that sound on the speakers you choose | Only to the speakers, TVs or phones **you select on your local network**, and only while you are streaming. It is not recorded or stored unless you turn on *Record to a file*. SoundBeam never captures your screen image and never uses the microphone itself. |
| **Now-playing information** (song title, artist, album, cover art) via notification access, **only if you allow it** | To show what's playing on speakers that can display it | Only to the speakers/TVs you are streaming to. |
| **Devices on your local network** (speaker names and addresses) | To list speakers you can play to | Stays on your phone. |
| **Your phone's device name** | So a friend can recognise your phone in *Watch together* | Only to phones on your local network that are looking for it. |
| **Settings** (chosen speakers, volumes, equalizer, pairing keys for AirPlay devices) | To remember your choices | Stored only on your phone. Deleted when you uninstall the app. |
| **Recordings** (only if you turn on *Record to a file*) | Saving a copy of what you stream | Saved only on your phone, in the app's own folder. |
| **Bluetooth headphones** (names and addresses of headphones paired with your phone, and whether they're connected), via the *Nearby devices* permission, **only if you set up headphone switching** | To move your headphones to whichever of your devices starts playing | Only to your own devices that use the same pair code. |
| **Headphone switching messages** (your phone's name, your headphones' names, whether something is playing here or a call is on), **only if you set up headphone switching** | So your devices can hand the headphones over, like AirPods between an iPhone and a Mac | Directly between your devices over Bluetooth LE or your local network. If the *Internet relay* path is on (you can turn it off), also through the public [ntfy.sh](https://ntfy.sh) relay, end-to-end encrypted (AES-256-GCM, with a key made from your pair code) and sent with "do not cache": the relay sees your internet address and when messages pass, like any web server, but can't read them. |

## What SoundBeam does not do

- It does not collect, sell or share personal data with the developer or any third party.
- It has no servers of its own. Its only use of the internet is the optional headphone-switching relay described above, which carries encrypted messages between your own devices and nothing else.
- It contains no advertising, analytics, tracking or crash-reporting SDKs.
- It does not require an account.

## Data security

Audio is sent directly between your phone and your devices over your local network. Headphone-switching messages are signed with a key made from your pair code (devices without it are ignored), and encrypted end to end when they go through the internet relay. The pair code is the key: keep it to yourself, and pick a new one in the Windows app if someone else has seen it. AirPlay 2 audio is encrypted by the AirPlay protocol; other protocols (DLNA, Sonos, HEOS, Chromecast, AriaCast and SoundBeam Live) send audio unencrypted on your local network, as those systems require.

## Children

SoundBeam is not directed at children and does not knowingly collect any data from anyone.

## Your choices

You can revoke notification access, microphone access, Nearby devices or any other permission at any time in Android's settings. *Turn off switching* in the Headphones tab forgets the pair code and stops everything headphone switching does; each path (Bluetooth, Wi-Fi, internet relay) can also be turned off on its own. Uninstalling the app removes all of its data.

## Changes

Changes to this policy are published in the project repository with an updated date above.
