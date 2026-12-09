# App to Mic for Linux and macOS

The Linux and macOS builds of App to Mic: same nodes and the same look, with Avalonia for the window and PipeWire
(Linux) or Core Audio (macOS) for the sound. macOS is described [below](#macos).

The Linux build: Avalonia for the window and PipeWire for the sound.
It needs PipeWire (with `pipewire-pulse` and WirePlumber) and ffmpeg. The Windows sources one folder up are not used,
apart from `engine/server.py` and `engine/languages.tsv`, so keep the whole `AppToMic` folder together when building.

## Install

Packages are on the [releases page](https://github.com/Kinggregv2/AppToMic/releases), numbered in the order most people
need them (1 Windows, 2 Debian/Ubuntu, 3 Fedora, 4 Arch, 5–6 macOS, 7 other Linux, 8–9 ARM). They carry their own .NET
and pull in what the program needs.

**Arch, CachyOS** (and what is built on them)

```sh
sudo pacman -U ./4-Arch-apptomic-*-x86_64.pkg.tar.zst
```

**Debian 13, Ubuntu 24.04 or newer** (and what is built on them)

```sh
sudo apt install ./2-Debian-Ubuntu-apptomic_*_amd64.deb
```

**Fedora**

```sh
sudo dnf install ./3-Fedora-apptomic-*.x86_64.rpm
```

Fedora's own ffmpeg (`ffmpeg-free`) leaves out some formats; the full one is in RPM Fusion.

**Anything else:** unpack `7-Linux-other-AppToMic-*-linux-x64.tar.gz` and run `AppToMic/AppToMic`.

### Raspberry Pi and other ARM computers

Every package also comes for ARM: the files starting with `8-ARM64` (64-bit) and `9-ARM32` (32-bit). Pick the one for your system's processor type (`uname -m` prints it):

| `uname -m` | Computers | Packages |
| --- | --- | --- |
| `aarch64` | Raspberry Pi 4, 400, 5, 500 with a 64-bit system (the default since 2022), Orange Pi 5, Radxa Rock 5, Pinebook Pro, Apple Silicon Macs with Asahi Linux, Snapdragon laptops with Linux | `apptomic_*_arm64.deb`, `apptomic-*.aarch64.rpm`, `apptomic-*-aarch64.pkg.tar.zst` (Arch Linux ARM), `AppToMic-*-linux-arm64.tar.gz` |
| `armv7l` | Raspberry Pi 4/400 (and 3) with a 32-bit system | `apptomic_*_armhf.deb`, `apptomic-*.armv7hl.rpm`, `apptomic-*-armv7h.pkg.tar.zst`, `AppToMic-*-linux-arm.tar.gz` |

Raspberry Pi OS uses PipeWire since 2023 ("Bookworm"). 4 GB of memory is enough; the speech engine wants 8 GB.
32-bit Intel PCs (`i686`) can't run the Linux version: .NET has no 32-bit Intel version for Linux. Windows (32-bit) runs on them.

### Elbrus

There is no Elbrus (e2k) build: .NET, which App to Mic is written in, doesn't exist for Elbrus. Elbrus systems (Elbrus OS,
Astra Linux, ALT Linux for e2k) can run 64-bit Intel/AMD Linux programs through the binary translator that comes with
them, so the way to run App to Mic there is the x64 download, `7-Linux-other-AppToMic-*-linux-x64.tar.gz`, in that x86-64 environment.
It also needs the x86-64 versions of PipeWire's client library (`libpulse`), fontconfig, FreeType, X11 and ICU there,
and ffmpeg for video. This is untested: if you have an Elbrus computer, please tell how it goes.

After installing a package, start "App to Mic" from the app menu or run `apptomic`.

### From the sources (Arch)

```sh
sudo pacman -S --needed dotnet-sdk pipewire pipewire-pulse wireplumber libpulse ffmpeg
bash build.sh --install
```

`build.sh` alone builds into `./publish` (run `./publish/AppToMic`). With `--install` it also copies the program to
`~/.local/share/AppToMic/app` and adds "App to Mic" to the app menu.

## Extra packages, only for the nodes that need them

Text to speech's system voice (`espeak-ng`) comes with every package. The .deb and .rpm also install the first two rows
on their own; the Arch package lists them as optional.

| For | Arch | Debian, Ubuntu | Fedora |
| --- | --- | --- | --- |
| Screen capture on Wayland (KDE, GNOME) | `gstreamer gst-plugins-base gst-plugins-good gst-plugin-pipewire xdg-desktop-portal` | `gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-pipewire xdg-desktop-portal` | `gstreamer1 gstreamer1-plugins-base gstreamer1-plugins-good pipewire-gstreamer xdg-desktop-portal` |
| YouTube | `yt-dlp` | `yt-dlp` | `yt-dlp` |
| Screen capture on X11 | `xorg-xrandr wmctrl` | `x11-xserver-utils wmctrl` | `xrandr wmctrl` |
| Typing recognised speech into other programs | `wtype`, `ydotool` or `xdotool` | same | same |
| Virtual camera | `v4l2loopback-dkms` | `v4l2loopback-dkms` | `akmod-v4l2loopback` (RPM Fusion) |
| Speech engine setup | `python curl` (`uv` optional) | `python3-venv curl` | `python3 curl` |

For the virtual camera, load the module after installing it:
`sudo modprobe v4l2loopback exclusive_caps=1 card_label="AppToMic Camera"`

A node that misses its tool says so on the node itself.

## Speech recognition and translation

Click **Speech engine** at the top of the window and press **Install** (tick the box for translation and voices too).
Or from a terminal:

```sh
apptomic-speech-setup            # speech to text (Whisper large-v3), about 5 GB
apptomic-speech-setup --extras   # also the translation model and the voices, about 4 GB more
```

Built from the sources, the same script is `~/.local/share/AppToMic/app/engine/setup.sh`.
It installs into `~/.local/share/AppToMic/engine`. An NVIDIA card is used when the driver is installed.

## Building the packages

```sh
bash package.sh 1.0.1     # needs dotnet-sdk, dpkg-deb and rpmbuild (makepkg for the Arch package); writes ./dist
```

## MIDI

The MIDI node plays through the Windows sound set. Copy `C:\Windows\System32\drivers\gm.dls` from a Windows
installation to `~/.local/share/AppToMic/gm.dls`.

## Coming from the Windows version

Things worth carrying over (the model files are the same on both systems):

| From Windows | To Linux |
| --- | --- |
| `engine\models` | `~/.local/share/AppToMic/engine/models`, before running `setup.sh` (it skips files that are already there) |
| `C:\Windows\System32\drivers\gm.dls` | `~/.local/share/AppToMic/gm.dls` |
| `%APPDATA%\AppToMic\graph.txt` | `~/.config/AppToMic/graph.txt`, or open it with Import… |

A layout from Windows opens as it is. Its Output node goes to the virtual microphone; apps and devices picked by
name have to be picked again.

## Where things are

| | |
| --- | --- |
| Settings and the autosaved layout | `~/.config/AppToMic` |
| Speech engine, models, `gm.dls` | `~/.local/share/AppToMic` |
| The virtual microphone other programs see | "AppToMic-Microphone" (PipeWire source `apptomic_mic`) |

## Differences from Windows

- "App output" moves a program's recording stream onto the virtual microphone and puts it back where it was on release.
- On Wayland the desktop asks which screen or window to share; the choice is remembered
  (`~/.config/AppToMic/screencast-token`). "Pick a screen or window…" asks again.
- The virtual camera is a v4l2loopback device, not a driver that ships with the program.

## Switches for troubleshooting

| Variable | Does |
| --- | --- |
| `APPTOMIC_DEBUG=1` | prints the ffmpeg / gst-launch command lines and their errors |
| `APPTOMIC_SCREEN=x11` | uses X11 screen capture even in a Wayland session |
| `APPTOMIC_GST="…"` | replaces the conversion part of the Wayland capture pipeline |
| `APPTOMIC_ENGINE=dir` | speech engine folder |
| `APPTOMIC_GRAPH=file` | layout file to use instead of `~/.config/AppToMic/graph.txt` |

`AppToMic --selftest` runs the sound path without the window (virtual microphone, a test tone, what is recorded back).

## macOS

Works on Apple Silicon (M1 and newer) and Intel Macs, macOS 14 (Sonoma) or newer; capturing an app's sound needs macOS 14.4 or
newer. Download the zip for your Mac from the [releases page](https://github.com/Kinggregv2/AppToMic/releases):
`macos-arm64` for Apple Silicon, `macos-x64` for Intel (Apple menu → About This Mac shows which: "Chip Apple M…" or
"Processor Intel …").

**Install:** unzip it and move **App to Mic** into Applications. The app is signed without a paid Apple certificate,
so the first time macOS refuses to open it: then go to **System Settings → Privacy & Security**, scroll down and
click **Open Anyway** (on macOS 14, right-click the app → Open also works). After that it opens normally.

**Also install** (free):

| What | Why | How |
| --- | --- | --- |
| [BlackHole](https://existential.audio/blackhole/) | the virtual microphone (the Mac version of VB-CABLE): App to Mic plays into "BlackHole 2ch", other apps pick "BlackHole 2ch" as their microphone | download it, or in Terminal: `brew install blackhole-2ch` (a second cable: `blackhole-16ch`) |
| [Homebrew](https://brew.sh) + ffmpeg | screen, camera, video files, YouTube | `brew install ffmpeg yt-dlp` |

Restart App to Mic after installing BlackHole.

**Permissions** (macOS asks the first time each is used; they are in System Settings → Privacy & Security):
Microphone, Screen & System Audio Recording (for screen capture and "App audio"), Camera, and Accessibility (only for
typing recognised speech into other apps).

**What works differently on a Mac:**

- **App audio** captures an app through macOS's own app-audio capture (14.4 or newer). "Mute in my headphones" mutes
  the app for you while it is captured, without changing its volume.
- **App output** can't switch another app's microphone (macOS doesn't allow that): it plays into the virtual cable and
  tells you which microphone to pick in that app.
- **Virtual cables** are BlackHole devices: install more with Homebrew; they can't be made or renamed from the app.
- **Screen input** captures whole screens (not single windows).
- **Virtual camera** isn't available: macOS needs a camera extension for that, which only apps like OBS bring. Show
  the picture in a Preview window and share that window instead.
- **Text to speech** uses macOS's own voices for "System voice".
- **Speech to text, translation and voices** install the same way (the "Speech engine" button); they run on the CPU.
- Settings, layouts and the speech engine are in `~/Library/Application Support/AppToMic`.

**Building it yourself** (on a Mac, with the .NET 10 SDK): `bash package-mac.sh` makes both zips in `dist/`.
