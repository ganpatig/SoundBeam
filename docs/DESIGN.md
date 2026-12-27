# How SoundBeam 1.0 works

SoundBeam does for Windows and Android what AirPlay and AirPods do between Apple devices. This page is the plan every
part of the two apps follows.

## Six rules

1. **One list, one tap.** This device, speakers, TVs and headphones are in one list. Tapping one plays there. Tapping its
   circle adds it to the others. If another of your devices uses it, it moves here. There is no Play button and there are
   no tabs.
2. **One volume: the speaker's own.** Volume keys, sliders, the speaker's buttons, its own app and your other devices all
   move the same number. A speaker's answer to a change is never taken for a new change (`VolumeLink`).
3. **Nothing waits for the network.** The list comes from memory and is checked in the background. The screen only draws
   finished pictures of the state (`Board`) and only sends wishes; it never takes a lock or talks to a speaker.
4. **The old sound goes on until the new one plays.** A device goes quiet when its speaker really plays, and is heard
   again the moment it stops.
5. **Asleep when nothing happens.** No scans, timers or links while nothing plays and no list is open. A device only
   listens while it holds something another one may want.
6. **Private.** No account, no server, no internet. Your devices talk to each other directly (Wi-Fi, else Bluetooth),
   encrypted with a key only they have.

## Why there is no account

Apple needs an Apple Account because its devices have to find each other's keys without ever meeting. Devices that sit in
the same room can swap a key once, directly. An account would add a server that knows who you are, which devices you have
and when you use them, a password to lose, and an outage that stops your speakers. It would make one thing easier: adding
a third device without having one of the others at hand. So SoundBeam pairs once, and that's all.

## The volume keys

| | How the keys reach the speaker |
|---|---|
| **Windows** | While this PC plays on a speaker, SoundBeam registers exactly three system hotkeys: volume up, down and mute (`VolumeKeys`). Windows then hands those keys to SoundBeam alone, so its own volume doesn't move and the PC stays quiet. No driver, no keyboard hook, no administrator rights; no other key is seen. The slider in Windows' quick settings is followed too (`PcVolume`). |
| **Android** | A media session with *remote* playback gets the keys and shows the speaker in Android's own volume panel. An app on screen that claims the media volume for itself (YouTube, Spotify) is caught by the phone's volume moving: the press goes to the speaker and the phone's volume goes back. It waits muted, two steps above zero, so either key moves it. Every report Android sends about it is one press, never more (`CaughtKeys`): the speaker stops when the finger does, on a busy phone too. |

`VolumeLink` (the same on both) keeps one number per speaker:

* **choose**: a key, a slider, another device. Shown at once; the newest value is sent as soon as the speaker took the last.
* **hear**: the speaker says its volume (AirPlay's DACP, Chromecast's status, UPnP, HEOS). Every value sent is remembered
  until the speaker has answered it, and the answer to the newest one settles those before it, so an answer is never taken
  for somebody turning the speaker's own knob. Anything else is somebody else's change: shown, never sent back.

## Moving sound

* A tap plays there: connect, wait until the speaker plays, then this device goes quiet.
* If another of your devices plays there, it is asked to let go first (`spwant` / `spfreed`). It frees the speaker at once
  and pauses its music, as an iPhone does; until the music has paused it stays silent, so nothing comes out of the wrong
  place. Without an answer the speaker is simply taken: it plays for whoever asks last.
* Something else playing there (an iPhone, the Sonos app) is taken over the same way, and SoundBeam never steals back.
* A PC that goes to sleep or shuts down pauses its music, frees its speakers and gives itself its own volume back.
  Nothing starts by itself when it wakes, so it never takes a speaker from whoever uses it by then.
* A Bluetooth speaker or headphones move with the headphone handoff (`Hub` / `HopService`).

## In step with a film

*Watch together* sends a film's sound to a friend's phone. A player shows each picture when its sound comes out of its **own**
device, so the picture waits for that device's headphones, and for nobody else's. SoundBeam makes the best of it:

* The sending side finds out how long the picture waits: it plays silence for a moment and asks the system what players ask
  (`OutputLag`, `PictureDelay`). It takes off how late the system hands it the sound, and tells the phone once a second how
  many ms after the sound its picture shows (`TYPE_DUE`; older versions ignore it).
* The PC sends each 10 ms the moment Windows has them, at Windows' rate (`DirectSound`). Speakers get theirs by another way,
  with a steady clock.
* The listening phone keeps in reserve only what its Wi-Fi needs. It learns that from every packet that comes late, and
  forgets it after two minutes (`LiveBuffer`). It makes up for clocks that don't run alike by playing up to 0.5 % faster or slower.
* It writes the sound just before Android's mixer comes for it (`LiveTrack`, `Pace`). A player that simply writes fills Android's
  whole buffer first: 200 ms and more with Bluetooth headphones.
* If the picture leaves it more time than it needs, it waits, so the sound never comes before the picture.
* The sending side asks a second time after ten seconds, then every two minutes. When a film starts a phone is busy, and
  Bluetooth headphones need a moment to find out how late they are.
* The number on the listening phone is good to a few ms for a film on a PC. For one on a phone it can be 25 ms off either way:
  Android copies the sound in rounds of 23 ms, and where the first one begins is chance. No app can see it.

| Measured | |
|---|---|
| Reserve for a good Wi-Fi | 20 to 30 ms, where 0.9 and 1.0.0 kept 40 to 70 |
| Waiting in Android's buffer | about 10 ms, where they had 200 |
| Windows hands the sound on | 29 ms after taking it, 10 ms after it's heard on the PC |
| Android hands the sound on | 129 ms after taking it: its capture works in rounds of 1024 frames, and keeps several in reserve |
| From the picture to the listener, both on an emulated phone | 168 to 207 ms in four starts; the app said 166 to 173 |
| When the picture shows, by what the film's phone says | 13 ms early to 17 ms late in four starts, 2 on average |

Up to 125 ms late usually goes unnoticed (ITU-R BT.1359). What's beyond an app's reach is the time a friend's Bluetooth
headphones take by themselves.

## Between your devices

Encrypted and signed (AES-256-GCM) with keys made from the pair code (PBKDF2, 600,000 rounds). Wi-Fi first (UDP 47810);
where there is no shared network, Bluetooth advertisements of 24 bytes. Nothing goes over the internet. `Proto.kt` and
`Proto.cs` describe every byte, and are tested against the same values. Both apps have to be 1.0 or newer.

What isn't encrypted: the sound to speakers that don't offer it (all but AirPlay 2), *Watch together*, and the link to
listen in a browser. The privacy policy says so too.

## Power

| When | What runs |
|---|---|
| Nothing plays, nothing open | Nothing on a timer. While a program on the PC keeps its sound open, its level is looked at once a second |
| The list is open | Search and volume of the other speakers, until it closes |
| Playing on a speaker | Capture, the stream, the speaker's volume |
| A friend listens | The stream. Two seconds after the last sound it rests, and after half a minute the listening phone lets its headphones rest too |
| Headphones shared between devices | Bluetooth LE listening, only while this device holds them or plays |
