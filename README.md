# AppToMic

Route audio between apps, your microphone and a virtual microphone on Windows, with a node editor.
Pick an app (a game, a browser, a music player…), process it, and send it into calls as if it were a mic.

Everything runs locally. No accounts, no telemetry, nothing sent anywhere.

**Download:** ready-made builds for Windows, Arch, Debian/Ubuntu and Fedora are on the
[releases page](https://github.com/Kinggregv2/AppToMic/releases). On Windows, unpack the zip and run `AppToMic.exe`.

**Linux:** see [linux/README.md](linux/README.md). The rest of this page is about Windows.

## What it can do

- **Inputs:** microphone, any app's audio (captured per app, and muted in your own headphones if you like),
  audio files (MP3, WAV, M4A, FLAC, WMA, MP4 audio), test tone, typed text.
- **Outputs:** any playback device or virtual cable, `.txt` text logs, WAV recording.
- **Voice cleanup:** noise suppression, keyboard/mouse click removal, noise gate, filters.
- **Volume & dynamics:** volume, auto loudness, compressor, limiter.
- **Tone & effects:** EQ, pitch shift, stereo/pan, reverb, echo, chorus, distortion, bitcrusher, robot voice.
- **Privacy:** voice anonymizer (pitch and formants shifted separately), mains-hum (ENF) removal,
  fake Doppler curves (decoy distant aircraft), metadata replacement.
- **Speech:** speech to text (Whisper large-v3, offline, on the GPU when available, streaming word by word),
  text to speech.
- **Routing & logic:** switch, A/B coupler, on/off signals (green wires) from a noise-gate detector, timer,
  manual switches and logic gates (AND, OR, XOR, NAND, NOR, XNOR, NOT). Every node has an "on" input.
- **Metadata:** every signal carries where it came from (microphone, app, file, …); logs and recordings include it.
- **Editor:** zoom, box selection, Blender-style searchable add menu (Shift+A), drop a wire on empty canvas
  to add a connected node, rename nodes, and a **Controls** page with every on/off switch as a big button.

## Requirements

- Windows 10 or 11 (64-bit). .NET Framework 4.8 is part of Windows.
- A virtual audio cable so other apps can use the output as a microphone. The app offers a one-click install of
  [VB-CABLE](https://vb-audio.com/Cable/) (free, by VB-Audio; downloaded from their site, not bundled).
- Optional, for speech to text: run `engine\setup.ps1` (see below). An NVIDIA GPU makes it fast; it also runs on the CPU.
- Optional, for the YouTube node: [yt-dlp](https://github.com/yt-dlp/yt-dlp) as `tools\yt-dlp.exe` next to `AppToMic.exe` (not bundled).

## Build

No SDK needed; it builds with the C# compiler that ships with Windows:

```
build.cmd
```

This produces `AppToMic.exe` next to the sources.

## Speech engine (optional)

Speech to text uses a small private Python inside `engine\` (it doesn't touch any Python you have installed).
From the `engine` folder, in PowerShell:

```
powershell -ExecutionPolicy Bypass -File setup.ps1
```

It downloads, all from the official sources: Python 3.13 (python.org), faster-whisper + CTranslate2 + NVIDIA cuBLAS/cuDNN
(PyPI), and Whisper large-v3 (Systran, Hugging Face, ~3 GB). Add `-Extras` to also get the multilingual
translation model (NLLB-200 3.3B, ~3.3 GB) and voice packages that `engine\server.py` can use.

## Using it

1. Run `AppToMic.exe`. It starts processing straight away; your layout is saved automatically.
2. Right-click (or Shift+A) to add nodes; drag from a right-hand dot to an input to connect.
   Blue wires are audio, orange text, green on/off.
3. In the app you call with (Discord, …) choose **CABLE Output** as the microphone.

Mouse: middle-drag pans, left-drag on empty space selects, Ctrl+wheel zooms, Ctrl+0 resets zoom,
Delete removes the selection, double-click a value to reset it.

## License

Public domain ([The Unlicense](LICENSE)). Do whatever you want with it; no credit needed.
