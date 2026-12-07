# App to Mic for Linux

The Linux build of App to Mic: same nodes and the same look, with Avalonia for the window and PipeWire for the sound.
It needs PipeWire (with `pipewire-pulse` and WirePlumber) and ffmpeg. The Windows sources one folder up are not used,
apart from `engine/server.py` and `engine/languages.tsv`, so keep the whole `AppToMic` folder together when building.

## Install

Packages are on the [releases page](https://github.com/Kinggregv2/AppToMic/releases). They carry their own .NET
and pull in what the program needs.

**Arch, CachyOS** (and what is built on them)

```sh
sudo pacman -U apptomic-*-x86_64.pkg.tar.zst
```

**Debian 13, Ubuntu 24.04 or newer** (and what is built on them)

```sh
sudo apt install ./apptomic_*_amd64.deb
```

**Fedora**

```sh
sudo dnf install ./apptomic-*.x86_64.rpm
```

Fedora's own ffmpeg (`ffmpeg-free`) leaves out some formats; the full one is in RPM Fusion.

**Anything else:** unpack `AppToMic-*-linux-x64.tar.gz` and run `AppToMic/AppToMic`.

After installing a package, start "App to Mic" from the app menu or run `apptomic`.

### From the sources (Arch)

```sh
sudo pacman -S --needed dotnet-sdk pipewire pipewire-pulse wireplumber libpulse ffmpeg
bash build.sh --install
```

`build.sh` alone builds into `./publish` (run `./publish/AppToMic`). With `--install` it also copies the program to
`~/.local/share/AppToMic/app` and adds "App to Mic" to the app menu.

## Extra packages, only for the nodes that need them

The .deb and .rpm install the first three rows on their own; the Arch package lists them as optional.

| For | Arch | Debian, Ubuntu | Fedora |
| --- | --- | --- | --- |
| Screen capture on Wayland (KDE, GNOME) | `gstreamer gst-plugins-base gst-plugins-good gst-plugin-pipewire xdg-desktop-portal` | `gstreamer1.0-tools gstreamer1.0-plugins-base gstreamer1.0-plugins-good gstreamer1.0-pipewire xdg-desktop-portal` | `gstreamer1 gstreamer1-plugins-base gstreamer1-plugins-good pipewire-gstreamer xdg-desktop-portal` |
| YouTube | `yt-dlp` | `yt-dlp` | `yt-dlp` |
| Text to speech | `espeak-ng` | `espeak-ng` | `espeak-ng` |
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
