# SoundBeam Privacy Policy

_Last updated: 21 December 2026, for version 1.0_

SoundBeam is a free, open-source app for Android and Windows. It plays the sound of other apps on speakers, TVs and phones on your own network, and moves speakers and Bluetooth headphones between your own devices. This policy says what it sees and what happens with it.

The short version: **no servers, no accounts, no ads, no analytics. SoundBeam doesn't use the internet at all.** What it sends goes to the speakers you tap and to your own devices, and nowhere else.

(Versions 0.8 and 0.9 could send encrypted messages through a public relay on the internet. That is gone.)

## Who we are

SoundBeam is an open-source project published at <https://github.com/ganpatig/SoundBeam>. Questions about this policy: open an issue at <https://github.com/ganpatig/SoundBeam/issues>.

## What SoundBeam sees, why, and where it goes

| What | Why | Where it goes |
|---|---|---|
| **The sound other apps play.** On Android this needs the permission to record audio and the question about recording or casting the screen; Android has no smaller one. | To play it on the speakers you choose | Only to the speakers, TVs or phones **you tap**, on your own network, and only while they play. SoundBeam never captures the picture on your screen. It keeps no sound, unless you start *Record*. |
| **The microphone**, only while *Play in step* runs | To hear the chirps it plays, and line your speakers up | Nowhere. The sound is measured and forgotten. |
| **The song that plays** (title, artist, album, cover). On Android only if you allow notification access; SoundBeam asks Android not to send it any notifications. | To show it in SoundBeam, and on speakers and TVs that can | Only to the speakers and TVs you play on. |
| **The speakers on your network**, and while the list is open, their volume and what they say they play | To show the list | Stays on the device. |
| **Your Bluetooth headphones and speakers** (names, addresses, whether they're connected), through Android's *Nearby devices* permission | To show them in the list, and to move them | Only to your own devices with the same pair code. |
| **What your devices tell each other**: their name, whether something plays or a call is on, which headphones they have, and which speakers they play on and how loud | So speakers and headphones can move between them, and each can change the other's volume | Directly from one of your devices to the other, over your Wi-Fi or by Bluetooth, always encrypted. A phone without a pair code says nothing. |
| **Your device's name** (you can change it in the settings) | So you recognise it | To your own devices, to speakers you play on, and in *Watch together* to phones on the same network. |
| **Settings** (volumes, equalizer, the pair code, keys of AirPlay speakers you paired with) | To remember them | Stay on the device, and are left out of Google's backup. |
| **Recordings**, only if you start one | You asked for it | A file on your device. |
| **A log**, on Windows (names of speakers and devices, and what happened; no songs, no sound) | To find out what went wrong | A file on your PC, which starts over when it's 2 MB large. It's never sent; you can attach it when you report a problem. |

## What SoundBeam doesn't do

- It doesn't collect, sell or share personal data, with the developer or anyone else.
- It doesn't use the internet. The links to the project page and the downloads open in your browser when you tap them.
- It has no advertising, analytics, tracking or crash reports in it.
- It needs no account.
- It doesn't find out where you are. Android 10 and 11 ask for the location permission before an app may listen for Bluetooth messages; SoundBeam uses it for that only, and newer versions of Android aren't asked for it.

## How it's protected

**Between your devices.** Every message is encrypted and signed (AES-256-GCM) with keys made from your pair code. Messages from anyone else are ignored, and so are old ones that someone recorded. What your devices say by Bluetooth looks random to others and carries nothing that would let someone recognise your device again half an hour later. The pair code is the key to all this: keep it to yourself. If someone has seen it, make a new one in the settings: on the PC next to the code, on the phone with *Leave* and *Make a code here instead*. Guessing codes is slow on purpose (600,000 rounds of PBKDF2).

**To speakers.** AirPlay 2 encrypts the sound. Older AirPlay speakers, Chromecast, Sonos, HEOS, DLNA and AriaCast don't offer that to apps like this one. Their stream has a secret address that is new every time, so others on your network can't just open it. Someone able to record your network's traffic could still listen.

**Watch together** with a friend's phone, and the **link to listen in a browser**, aren't encrypted either. On your home network or your phone's own hotspot that hardly matters. On a public Wi-Fi, someone with the right tools could listen in.

## Children

SoundBeam isn't directed at children, and doesn't knowingly collect any data from anyone.

## Your choices

Every permission can be taken back in Android's settings; SoundBeam then carries on without the part that needed it. *Leave* in the settings makes the phone forget the pair code, and with it your other devices. Uninstalling the phone app removes everything it stored. The Windows app keeps its settings and its log in `%LOCALAPPDATA%\SoundBeam`; delete that folder to remove them.

## Changes

Changes to this policy are published in the project repository, with a new date at the top.
