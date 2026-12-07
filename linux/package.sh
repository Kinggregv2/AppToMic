#!/usr/bin/env bash
# Builds installable packages into ./dist:
#   apptomic_<version>_amd64.deb          Debian, Ubuntu, Mint, …
#   apptomic-<version>-1.x86_64.rpm       Fedora
#   AppToMic-<version>-linux-x64.tar.gz   anything else: unpack and run AppToMic/AppToMic
# The packages carry their own .NET, so nothing .NET has to be installed where they run.
#
#   bash package.sh [version]        (default version: 1.0.0)
#
# Needs the .NET SDK, dpkg-deb and rpmbuild.
#   Arch:   sudo pacman -S --needed dotnet-sdk dpkg rpm-tools
#   Debian: sudo apt install dotnet-sdk-10.0 rpm        Fedora: sudo dnf install dotnet-sdk-10.0 dpkg rpm-build
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

VERSION="${1:-1.0.0}"
HOMEPAGE="https://github.com/Kinggregv2/AppToMic"
MAINTAINER="Kinggregv2 <Kinggregv2@users.noreply.github.com>"
SUMMARY="Route app audio and your microphone into a virtual microphone"

WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
ROOT="$WORK/root"                      # what ends up on the target, as it will lie there
APP="$ROOT/opt/apptomic"
mkdir -p "$APP" "$ROOT/usr/bin" "$ROOT/usr/share/applications" "$ROOT/usr/share/doc/apptomic" dist

dotnet publish -c Release -r linux-x64 --self-contained true -p:DebugType=none -o "$APP"

printf '#!/bin/sh\nexec /opt/apptomic/AppToMic "$@"\n' > "$ROOT/usr/bin/apptomic"
printf '#!/bin/sh\n# Installs the offline speech engine for the current user (see /usr/share/doc/apptomic/README.md).\nexec bash /opt/apptomic/engine/setup.sh "$@"\n' > "$ROOT/usr/bin/apptomic-speech-setup"
cat > "$ROOT/usr/share/applications/apptomic.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=App to Mic
Comment=$SUMMARY
Exec=apptomic
Terminal=false
Categories=AudioVideo;Audio;
EOF
cp README.md "$ROOT/usr/share/doc/apptomic/README.md"
cp ../LICENSE "$ROOT/usr/share/doc/apptomic/LICENSE"
# file modes by hand: sources kept on a Windows drive arrive with everything executable
find "$ROOT" -type d -exec chmod 755 {} +
find "$ROOT" -type f -exec chmod 644 {} +
chmod 755 "$APP/AppToMic" "$APP/engine/setup.sh" "$ROOT/usr/bin/apptomic" "$ROOT/usr/bin/apptomic-speech-setup"
[ -f "$APP/createdump" ] && chmod 755 "$APP/createdump"

# ---------------------------------------------------------------- .deb
DEB="$WORK/deb"; mkdir -p "$DEB/DEBIAN"; cp -a "$ROOT/." "$DEB/"
cat > "$DEB/DEBIAN/control" <<EOF
Package: apptomic
Version: $VERSION
Architecture: amd64
Maintainer: $MAINTAINER
Section: sound
Priority: optional
Installed-Size: $(du -sk "$ROOT" | cut -f1)
Homepage: $HOMEPAGE
Depends: libc6, libgcc-s1, libstdc++6, libicu78 | libicu77 | libicu76 | libicu75 | libicu74 | libicu72 | libicu71 | libicu70, libfontconfig1, libfreetype6, libx11-6, libice6, libsm6, libxrandr2, libxi6, libxcursor1, libxext6, libpulse0, pulseaudio-utils, pipewire, pipewire-bin, pipewire-pulse, wireplumber, ffmpeg
Recommends: gstreamer1.0-tools, gstreamer1.0-plugins-base, gstreamer1.0-plugins-good, gstreamer1.0-pipewire, xdg-desktop-portal, yt-dlp, espeak-ng
Suggests: wtype, ydotool, xdotool, x11-xserver-utils, wmctrl, v4l2loopback-dkms, python3-venv, curl
Description: $SUMMARY
 A node editor for sound: pick an app, your microphone, a file or the screen, process it,
 and send it into calls as if it were a microphone or a camera. Everything runs locally.
EOF
dpkg-deb --root-owner-group --build "$DEB" "dist/apptomic_${VERSION}_amd64.deb" >/dev/null

# ---------------------------------------------------------------- .rpm
RPM="$WORK/rpm"; mkdir -p "$RPM/SPECS"
cat > "$RPM/SPECS/apptomic.spec" <<EOF
Name:           apptomic
Version:        $VERSION
Release:        1
Summary:        $SUMMARY
License:        Unlicense
URL:            $HOMEPAGE
BuildArch:      x86_64
AutoReqProv:    no
Requires:       glibc, libgcc, libstdc++, libicu, fontconfig, freetype, libX11, libICE, libSM, libXrandr, libXi, libXcursor, libXext
Requires:       pulseaudio-libs, pulseaudio-utils, pipewire, pipewire-utils, pipewire-pulseaudio, wireplumber, /usr/bin/ffmpeg
Recommends:     gstreamer1, gstreamer1-plugins-base, gstreamer1-plugins-good, pipewire-gstreamer, xdg-desktop-portal, yt-dlp, espeak-ng
Suggests:       wtype, ydotool, xdotool, xrandr, wmctrl, python3, curl

# the files are a finished .NET program: no stripping, no debug packages, no build ids
%global debug_package %{nil}
%global __os_install_post %{nil}
%global __strip /bin/true
%define _build_id_links none

%description
A node editor for sound: pick an app, your microphone, a file or the screen, process it,
and send it into calls as if it were a microphone or a camera. Everything runs locally.

%install
mkdir -p %{buildroot}
cp -a "$ROOT/." %{buildroot}/

%files
%defattr(-,root,root,-)
/opt/apptomic
/usr/bin/apptomic
/usr/bin/apptomic-speech-setup
/usr/share/applications/apptomic.desktop
/usr/share/doc/apptomic
EOF
# format 4: readable by every rpm in use (a newer rpmbuild would otherwise write format 6)
rpmbuild -bb --quiet --target x86_64 --define "_topdir $RPM" --define "_rpmdir $RPM/out" --define "_rpmformat 4" "$RPM/SPECS/apptomic.spec"
cp "$RPM/out/x86_64/apptomic-${VERSION}-1.x86_64.rpm" dist/

# ---------------------------------------------------------------- .tar.gz
TAR="$WORK/tar/AppToMic"; mkdir -p "$TAR"; cp -a "$APP/." "$TAR/"
cp README.md ../LICENSE "$TAR/"
tar -C "$WORK/tar" --owner=0 --group=0 -czf "dist/AppToMic-${VERSION}-linux-x64.tar.gz" AppToMic

echo "Packages:"; ls -l dist | tail -n +2
