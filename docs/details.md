# GuluGuluStream details

The menus, command-line options, Wi-Fi behavior, security, protocol and test tools. Setup is in the [README](../README.md).

## Using it

### Mac menu

| Item | What it does |
|---|---|
| Status lines | Which PCs are connected, the signal level and the synced volume. A PC that tries to connect with the wrong code is shown here too. |
| PC Microphone | *not in use*, *in use, receiving* (with its level), *waiting for the PC*, or *driver not installed*. |
| Speakers on PC | Where the PC plays the Mac's audio, e.g. headphones instead of speakers. Same setting as *Speakers* in the PC's tray menu. |
| Stream to Windows | Turn off to pause. The Mac plays its own audio again. |
| Mute Mac speakers while streaming | On by default. Turn off to hear the audio on both computers. |
| Open at Login | On by default. Also listed under System Settings → General → Login Items. |
| Pair a PC… | Shows the pairing code; copy it or make a new one. |
| Audio Recording Permission… | Opens the System Settings page for the audio permission. |
| Show Log | Opens `~/Library/Logs/GuluGuluStream.log`. |

To use the PC's microphone, pick **PC Microphone** as the input in any app (or in System Settings → Sound → Input). The PC only sends its mic while some app on the Mac is actually recording from it.

### Windows tray menu

| Item | What it does |
|---|---|
| Speakers | *Windows default* (follows the default device) or a specific device. If the chosen device is unplugged, the default is used until it's back. |
| Microphone for the Mac | Which microphone the Mac gets as PC Microphone, and *Mute microphone*. |
| Sync volume with Mac | On by default. Turn off to set the two volumes separately. |
| Mute Mac audio | Silences the receiver without disconnecting. |
| Delay | How much audio is buffered: *Lowest* or *Low* for wired networks, *High* if the sound drops out over Wi-Fi. |
| Mac address | Type the Mac's IP address if discovery doesn't find it, e.g. when the computers are on different subnets. |
| Pair with Mac… | Type the code from the Mac. |
| Start with Windows | Creates one Task Scheduler logon task, "GuluGuluStream Receiver", that runs as you without admin rights. Same as `--install-startup` / `--uninstall-startup`. |
| Open log | Opens `%APPDATA%\GuluGuluStream\receiver.log`. |

The first time a Mac app uses the PC's microphone, Windows must allow desktop apps to use the microphone: **Settings → Privacy & security → Microphone → Let desktop apps access your microphone**.

### Receiver command-line options

| Option | What it does |
|---|---|
| `--pair <code>` | Saves the pairing code from the Mac, then exits. |
| `--list-devices` | Prints the speakers and microphones Windows has. |
| `--set-output <name>` / `--set-mic <name>` | Picks the speakers or microphone by part of its name (or `default`). Run while the tray app isn't running. |
| `--host <ip>` | Connects to that Mac instead of searching. |
| `--latency <ms>` | Sets the buffer size. |
| `--run-for <s>` | Streams for that many seconds without a tray icon, prints stats, then exits. |
| `--test-tone <s>` | Plays a tone on the speakers without using the network. |
| `--install-startup` / `--uninstall-startup` | Adds or removes the logon task. |

## Wi-Fi

Sound works over Wi-Fi, but a cable on the Mac is better, mainly because of one thing: whenever the Mac's Wi-Fi scans for networks (for example when you open the Wi-Fi menu), its radio leaves your network's channel for a moment. Audio stops arriving and then comes in a burst.

The receiver handles this as well as it can:

- The first gap is a short dropout; it can't be avoided, because the audio simply isn't there yet.
- After that, the receiver temporarily keeps 150 ms of audio in hand, so the rest of the scan (which comes in several short gaps) is inaudible. After 20 seconds without another gap it shrinks back to the normal delay, slowly enough that you can't hear it.
- A late burst is dropped within half a second, so the delay never stays high.

If the sound still drops out over Wi-Fi, choose **Delay → High** on the PC. With an Ethernet cable on the Mac none of this happens.

## Security

The pairing code is 80 random bits. Both computers turn it into a key, and every packet after discovery is signed with a key made fresh for each connection (HMAC-SHA256, with a counter against replayed control packets). Devices without the code:

- can't make the Mac send them its audio,
- can't get the PC's microphone,
- can't change the volume or the PC's speakers,
- can't send fake audio or microphone sound to either computer.

What pairing does **not** do: the audio itself is signed, not encrypted. Someone who can already see the traffic between the two computers (for example on an open Wi-Fi network) could listen to it. On a home network with a cable or WPA2/WPA3 Wi-Fi that isn't a practical concern, but don't use GuluGuluStream across networks you don't trust.

Keep the code to yourself, and make a new one (**Pair a PC… → New Code…**) if you think someone else has it. The code is stored in the Mac's preferences (`com.gulugulustream.sender`) and in `%APPDATA%\GuluGuluStream\receiver.ini` on the PC, and is never written to a log.

## Disk use

Neither app keeps files that grow over time:

- **Logs** rotate at 512 KB. The previous log is kept as `*.old.log`, so each computer holds at most about 1 MB of GuluGuluStream logs. A message identical to one written in the last minute is counted instead of written again.
  - Mac: `~/Library/Logs/GuluGuluStream.log` and `GuluGuluStream.old.log`
  - Windows: `%APPDATA%\GuluGuluStream\receiver.log` and `receiver.old.log`
- **Settings** are a few bytes: Mac preferences under `com.gulugulustream.sender`, and `%APPDATA%\GuluGuluStream\receiver.ini` on Windows.
- **Audio capture** on the Mac uses a private tap and capture device that exist only while streaming.

## How it works

- **Capture on the Mac:** a Core Audio *process tap* captures the full system mix. While a PC is listening, the tap mutes the Mac's speakers ("muted when tapped").
- **Transport:** UDP port **47800**. Audio is 16-bit stereo PCM at the Mac's sample rate (usually 48 kHz), at most 240 frames per packet.
- **Firewall-friendly:** the PC always talks first. It broadcasts a discovery packet and then sends a keepalive every second, and the Mac answers on that same flow. The Windows firewall needs no inbound rule and no admin rights.
- **Playback on Windows:** WASAPI shared mode. A jitter buffer holds about 40 ms by default. A 64-tap windowed-sinc resampler converts sample rates if needed and adjusts its ratio very slightly, so the buffer stays level while the two computers' clocks drift apart.
- **Volume sync:** the Mac reads and sets its output device's main volume; the PC reads and sets the chosen speakers' Windows volume. Audio is sent at full level, so the Mac's maximum is the PC's maximum. When the PC connects or switches speakers, the PC's level wins, so switching to headphones never suddenly gets loud. Each side ignores the change it just made itself, so values don't bounce back and forth.
- **Microphone:** `PCMicrophone.driver` is built from [BlackHole](https://github.com/ExistentialAudio/BlackHole) 0.7.1 (GPL-3.0) as two linked devices: *PC Microphone* (input, visible) and *PC Microphone Feed* (output, hidden). When an app starts recording from PC Microphone, the Mac tells the PC (a flag in its replies). The PC captures its microphone with WASAPI and sends 16-bit mono packets; the Mac buffers about 30 ms, resamples to the driver's rate and plays them into PC Microphone Feed, which comes out of PC Microphone. Two seconds after the last Mac app stops recording, the PC closes its microphone again.

### Protocol (version 2)

Every datagram starts with an 8-byte header: `"ASTR"`, a type byte, the version byte (`2`), and two reserved bytes. All numbers are little-endian.

Except for discover and announce, every packet is signed: after the header and body come a counter (u32) and the first 16 bytes of HMAC-SHA256 over header + body + counter.

- Pairing key: `K = SHA-256("AudioStream pairing v2:" + code)`, where the code is the 16 characters in upper case without dashes (O read as 0, I and L as 1).
- Connection key: `S = HMAC-SHA256(K, "session" + pcNonce + macNonce)`, with a fresh random 16-byte nonce from each side for every connection.

Connecting:

1. The PC broadcasts **discover**; the Mac replies with **announce**.
2. The PC sends **subscribe** mode 0 (hello) with its nonce, signed with `K`.
3. The Mac replies with **ack** carrying its nonce, signed with `S`. The PC checks the signature, which proves the Mac knows the code.
4. The PC sends **subscribe** mode 1 (keepalive) every second, signed with `S`. The first valid one proves the PC knows the code, and the Mac starts sending audio.

If the Mac gets a keepalive for a connection it doesn't know (for example, after it restarted), it sends an announce, and the PC says hello again. Control packets must carry a higher counter than the last one; audio and microphone packets aren't checked for order, since UDP may reorder them and their sequence numbers handle that.

| Type | Direction | Body | Signed with |
|---|---|---|---|
| `0x01` discover | PC → broadcast | none | unsigned |
| `0x02` announce | Mac → PC | Mac name (UTF-8) | unsigned |
| `0x03` subscribe | PC → Mac, every 1 s | mode u8 (0 = hello, 1 = keepalive), PC nonce (16 bytes), PC name (UTF-8) | `K` for hello, `S` for keepalive |
| `0x04` bye | PC → Mac | none | `S` |
| `0x05` ack | Mac → PC | flags u8 (bit 0 = streaming enabled, bit 1 = a Mac app wants the PC's microphone), Mac nonce (16 bytes), Mac name (UTF-8) | `S` |
| `0x06` volume | both ways | volume f32 (0–1, slider position), muted u8 | `S` |
| `0x07` speakers | PC → Mac, on connect, on change and every 10 s | count u8, chosen u8 (0 = Windows default, 1…n, 255 = chosen device not connected), playing u8 (0 = unknown, 1…n), each device name as length u8 + UTF-8, then the missing device's name if chosen = 255 | `S` |
| `0x08` choose speakers | Mac → PC | device name (UTF-8); empty = Windows default | `S` |
| `0x10` audio | Mac → PC | seq u32, sample rate u32, channels u8 (2), bits u8 (16), frames u16, interleaved int16 samples | `S` |
| `0x11` microphone | PC → Mac | same layout as audio, with 1 channel and at most 480 frames | `S` |

The Mac stops serving a receiver that sends no valid keepalive for 4 seconds. The PC treats the Mac as gone after 5 seconds without hearing from it.

## Testing without a PC

The scripts in `tools/` talk to the Mac app like a receiver would. They take the pairing code from the `GULUGULUSTREAM_CODE` environment variable, or, when run on the Mac that is sending, from the app's settings. Nothing is played aloud.

- `python3 tools/test_receiver.py [host] [seconds] [out.wav]` pairs, records the Mac's audio, and prints packet and level stats.
- `python3 tools/fake_pc_mic.py [host] [seconds]` pretends to be the PC's microphone and sends a 440 Hz tone whenever a Mac app records from PC Microphone.
- `tools/miccheck.swift` records from PC Microphone like an app would and prints the level. Build it with `swiftc -O tools/miccheck.swift -o miccheck`, then run `./miccheck [seconds]`.

## Files

```
mac/            Swift sources, Info.plist, build.sh, AppIcon.icns (drawn by icon/make-icon.swift)
mac/driver/     PC Microphone driver: BlackHole source (GPL-3.0), build-driver.sh, install-driver.sh
windows/        GuluGuluStreamReceiver.cs, build.bat
tools/          test scripts (see above)
dist/           build output (not in git)
```
