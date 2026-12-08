<div align="center">

![GuluGuluStream](docs/banner.webp)

<h3>Low-latency Mac ↔ Windows audio bridge over your local network.</h3>

<p>
  Stream your Mac's system audio to your Windows PC's speakers or headphones at <strong>~50–70 ms</strong> latency — and bring your PC's microphone back to your Mac as a native input.
</p>

<p>
  <a href="#quick-start"><img src="https://img.shields.io/badge/macOS-14.2%2B-00d4ff?style=for-the-badge&logo=apple&logoColor=white" alt="macOS 14.2+" /></a>
  <a href="#quick-start"><img src="https://img.shields.io/badge/Windows-10%20%2F%2011-7b61ff?style=for-the-badge&logo=windows&logoColor=white" alt="Windows 10/11" /></a>
  <a href="docs/details.md#how-it-works"><img src="https://img.shields.io/badge/Latency-50--70ms-d946ef?style=for-the-badge" alt="Latency 50-70ms" /></a>
  <a href="#quick-start"><img src="https://img.shields.io/badge/Dependencies-Zero-ec4899?style=for-the-badge" alt="Zero Dependencies" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-GPL--3.0-1f2937?style=for-the-badge" alt="License GPL-3.0" /></a>
</p>

<p>
  <a href="#why-gulugulustream">Features</a> ·
  <a href="#how-it-works">How It Works</a> ·
  <a href="#quick-start">Quick Start</a> ·
  <a href="#use-the-pcs-microphone-on-mac">PC Microphone</a> ·
  <a href="#tips--troubleshooting">Tips</a> ·
  <a href="docs/details.md">Full Docs</a>
</p>

</div>

---

## Why GuluGuluStream?

Using a Mac and a Windows PC on the same desk usually means juggling two headsets, an audio mixer, or clunky virtual cables. **GuluGuluStream** turns your Windows PC into your Mac's wireless (or wired) audio hub — natively, with zero third-party runtimes.

- **~50–70 ms End-to-End Latency** — Uncompressed 16-bit stereo PCM over UDP (`:47800`) with a 64-tap windowed-sinc adaptive resampler that smoothly tracks clock drift.
- **Native on Both Sides, Zero Dependencies** — Pure Swift universal binary (`arm64` + `x86_64`) using macOS Core Audio *process taps* on the Mac; single-file C# WASAPI receiver compiled with Windows' built-in `.NET` compiler. No SDKs, no admin rights, no firewall rules.
- **Two-Way Volume & Output Control** — Your Mac's volume keys control the PC's speakers, and you can switch between your PC's speakers and headphones right from the Mac menu bar.
- **On-Demand PC Microphone** — Optional virtual driver exposes your PC's mic on macOS as **PC Microphone**. Your PC only opens the mic while a Mac app is actually recording.
- **Wi-Fi Resilient** — Automatically absorbs macOS Wi-Fi scan bursts with an adaptive buffer that smoothly relaxes back to low latency once the link is steady.
- **Authenticated Pairing** — 80-bit pairing code with per-session `HMAC-SHA256` packet signing and replay protection.

---

## How It Works

```mermaid
flowchart LR
    subgraph Mac["macOS 14.2+ (Menu Bar App)"]
        TAP["Core Audio Process Tap<br/>(System Mix)"]
        MIC_DRV["PC Microphone<br/>(Optional BlackHole Driver)"]
        VOL_M["Volume & Output Sync"]
    end

    subgraph LAN["Local Network · UDP :47800 · HMAC-SHA256"]
        NET(("ASTR v2<br/>16-bit PCM"))
    end

    subgraph PC["Windows 10 / 11 (Tray App)"]
        WASAPI_OUT["WASAPI Playback<br/>(Jitter Buffer + 64-tap Resampler)"]
        WASAPI_IN["WASAPI Mic Capture<br/>(On-Demand)"]
        VOL_W["Windows Volume & Devices"]
    end

    TAP -- "Stereo PCM" --> NET --> WASAPI_OUT
    WASAPI_IN -- "Mono PCM" --> NET --> MIC_DRV
    VOL_M <--> NET <--> VOL_W
```

> [!NOTE]
> The PC always initiates discovery and keepalives, so the Mac replies on the same flow — **no inbound Windows Firewall rules or administrator privileges required**.

---

## Requirements

| Platform | Requirements |
|---|---|
| **Mac** | macOS **14.2** or later + Xcode Command Line Tools (`xcode-select --install`) |
| **Windows PC** | Windows **10** or **11** (no admin rights or extra downloads needed) |
| **Network** | Same LAN — wired Ethernet on the Mac gives the lowest, most consistent latency |

---

## Quick Start

### 1. Build & Run on Mac

```bash
git clone https://github.com/DoppeyFR67/GuluGuluStream.git
cd GuluGuluStream
mac/build.sh
```

1. Copy `dist/GuluGuluStream.app` to `/Applications` and launch it — a speaker icon appears in your menu bar.
2. Grant **System Audio Recording** and **Local Network** permissions when macOS prompts you.

### 2. Build & Run on Windows

```bat
git clone https://github.com/DoppeyFR67/GuluGuluStream.git
cd GuluGuluStream
windows\build.bat
windows\GuluGuluStreamReceiver.exe
```

A speaker icon appears in your system tray.

### 3. Pair Once

1. **On Mac:** Click the menu bar icon → **Pair a PC…**
2. **On PC:** Click the tray icon → **Pair with Mac…** and enter the code.

That's it — your PC will discover your Mac automatically and start playing its audio.

---

## Use the PC's Microphone on Mac

*Optional — skip this if you only need Mac → PC audio.*

1. On your Mac, build and install the virtual mic driver (prompts for your admin password):
   ```bash
   mac/driver/build-driver.sh
   mac/driver/install-driver.sh
   ```
2. Select **PC Microphone** as your input device in any Mac app (or **System Settings → Sound → Input**).

> [!TIP]
> If the Mac receives silence from **PC Microphone**, open Windows **Settings → Privacy & security → Microphone** and enable **Let desktop apps access your microphone**.

---

## Tips & Troubleshooting

- **Hearing your Mac's own speakers again:** Mac speakers stay muted while streaming. Toggle off **Stream to Windows** in the Mac menu bar to pause streaming and restore Mac audio.
- **Audio dropouts over Wi-Fi:** Set **Delay → High** in the Windows tray menu, or connect the Mac via Ethernet.
- **Auto-start with Windows:** Enable **Start with Windows** in the Windows tray menu (registers a user-level logon task, no admin needed).
- **Independent volume control:** Mac volume keys sync to the PC by default. Uncheck **Sync volume with Mac** in the PC tray menu to decouple them.
- **Network trust:** Only your paired Mac and PC can talk to each other. Packets are **signed (`HMAC-SHA256`), not encrypted**, so use GuluGuluStream only on a network you trust.

---

## Deep Dive

Want the full reference? Check out **[docs/details.md](docs/details.md)** for:

- Every Mac menu bar and Windows tray option
- Windows receiver CLI flags (`--pair`, `--latency`, `--host`, `--test-tone`, etc.)
- How Wi-Fi scan burst recovery and clock-drift resampling work
- Full **ASTR v2** binary protocol specification and security model
- Standalone Python/Swift test tools in `tools/`

---

## License & Credits

Licensed under **GPL-3.0** — see [LICENSE](LICENSE).

The optional **PC Microphone** driver (`mac/driver/BlackHole`) is built from [BlackHole](https://github.com/ExistentialAudio/BlackHole) by Existential Audio (GPL-3.0).

---

## Star History

<div align="center">

[![Star history chart](https://api.star-history.com/svg?repos=DoppeyFR67/GuluGuluStream&type=Date)](https://star-history.com/#DoppeyFR67/GuluGuluStream&Date)

</div>
