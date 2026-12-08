![GuluGuluStream](docs/banner.webp)

Play your Mac's sound on your Windows PC's speakers over your home network, with about 50 to 70 ms of delay on a wired network. The PC's microphone also shows up on the Mac as **PC Microphone**.

## What you need

- A Mac with macOS 14.2 or later, plus the Xcode command line tools (`xcode-select --install`).
- A Windows 10 or 11 PC. No admin rights needed.
- Both on the same network. A cable on the Mac works best.

## Setup

On the Mac:

1. Run `mac/build.sh`.
2. Copy `dist/GuluGuluStream.app` to Applications and open it. A speaker icon appears in the menu bar.
3. Allow **System Audio Recording** and **Local Network** when macOS asks.

On the PC:

1. Run `windows\build.bat`.
2. Run `windows\GuluGuluStreamReceiver.exe`. A speaker icon appears in the tray.

Pair them once:

1. On the Mac, click the menu bar icon and choose **Pair a PC…**.
2. On the PC, click the tray icon, choose **Pair with Mac…** and type the code.

The PC now finds the Mac and plays its sound.

## Use the PC's microphone on the Mac

This part is optional.

1. On the Mac, run `mac/driver/build-driver.sh`, then `mac/driver/install-driver.sh`. It asks for your admin password.
2. In any Mac app, pick **PC Microphone** as the input.

If the Mac gets no sound, open Windows **Settings > Privacy & security > Microphone** and turn on **Let desktop apps access your microphone**.

## Tips

- While the PC plays, the Mac's own speakers stay muted. Turn off **Stream to Windows** in the Mac menu to hear the Mac again.
- Sound drops out over Wi-Fi? On the PC, choose **Delay > High**, or plug the Mac into the router.
- To start with Windows, turn on **Start with Windows** in the tray menu.
- The Mac's volume keys also set the PC's volume. Turn off **Sync volume with Mac** on the PC to stop that.
- Only your paired Mac and PC can talk to each other. The audio is signed, not encrypted, so only use GuluGuluStream on a network you trust.

All menus, options and the protocol are in [docs/details.md](docs/details.md).

## License

GPL-3.0, see [LICENSE](LICENSE). The PC Microphone driver is built from [BlackHole](https://github.com/ExistentialAudio/BlackHole) by Existential Audio (GPL-3.0). Its source is in `mac/driver/BlackHole`.

## Star history

[![Star history chart](https://api.star-history.com/svg?repos=DoppeyFR67/GuluGuluStream&type=Date)](https://star-history.com/#DoppeyFR67/GuluGuluStream&Date)
