#!/usr/bin/env bash
# Builds installable packages into ./dist, for three kinds of processor:
#   x64    64-bit Intel/AMD PCs
#   arm64  64-bit ARM: Raspberry Pi 4/5/400/500 with a 64-bit system, other ARM boards and laptops
#   arm    32-bit ARM: Raspberry Pi with a 32-bit system (armv7)
# For each one (shown for x64):
#   audionodes_<version>_amd64.deb          Debian, Ubuntu, Mint, Raspberry Pi OS, …   (arm64 / armhf)
#   audionodes-<version>-1.x86_64.rpm       Fedora                                     (aarch64 / armv7hl)
#   audionodes-<version>-1-x86_64.pkg.tar.zst   Arch, CachyOS, Arch Linux ARM … (aarch64 / armv7h; only where makepkg exists)
#   AudioNodes-<version>-linux-x64.tar.gz   anything else: unpack and run AudioNodes/AudioNodes   (linux-arm64 / linux-arm)
# (32-bit Intel PCs can't be built for: .NET has no 32-bit Intel version for Linux.)
#   ARCHES="arm64" bash package.sh 1.2.3    only some of them
# The packages carry their own .NET, so nothing .NET has to be installed where they run.
#
#   bash package.sh [version]               (default version: 1.0.0)
#   bash package.sh <version> --arch-only   only the Arch package, made from the .tar.gz already in ./dist
#
# Needs the .NET SDK, dpkg-deb and rpmbuild; makepkg with fakeroot for the Arch package.
#   Arch:   sudo pacman -S --needed dotnet-sdk dpkg rpm-tools fakeroot
#   Debian: sudo apt install dotnet-sdk-10.0 rpm        Fedora: sudo dnf install dotnet-sdk-10.0 dpkg rpm-build
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

VERSION="${1:-1.0.0}"
ARCH_ONLY=0; [ "${2:-}" = "--arch-only" ] && ARCH_ONLY=1
HOMEPAGE="https://github.com/Kinggregv2/AppToMic"
MAINTAINER="Kinggregv2 <Kinggregv2@users.noreply.github.com>"
SUMMARY="Route app audio and your microphone into a virtual microphone"

mkdir -p dist

pack() {
local RID_ARCH="$1" DEBARCH RPMARCH PACARCH
case "$RID_ARCH" in
    x64)   DEBARCH=amd64; RPMARCH=x86_64;  PACARCH=x86_64 ;;
    arm64) DEBARCH=arm64; RPMARCH=aarch64; PACARCH=aarch64 ;;
    arm)   DEBARCH=armhf; RPMARCH=armv7hl; PACARCH=armv7h ;;
    *) echo "Unknown processor type: $RID_ARCH"; return 1 ;;
esac
local TARBALL="dist/AudioNodes-${VERSION}-linux-${RID_ARCH}.tar.gz"
if [ "$ARCH_ONLY" = 1 ] && [ ! -f "$TARBALL" ]; then echo "No $TARBALL: skipping $RID_ARCH"; return 0; fi
echo "=== $RID_ARCH"
WORK="$(mktemp -d)"
ROOT="$WORK/root"                      # what ends up on the target, as it will lie there
APP="$ROOT/opt/audionodes"
mkdir -p "$APP" "$ROOT/usr/bin" "$ROOT/usr/share/applications" "$ROOT/usr/share/doc/audionodes"

if [ "$ARCH_ONLY" = 1 ]; then
    tar -xzf "$TARBALL" -C "$APP" --strip-components=1 --no-same-owner
    rm -f "$APP/README.md" "$APP/LICENSE"
else
    dotnet publish -c Release -r "linux-$RID_ARCH" --self-contained true -p:DebugType=none -o "$APP"
fi

printf '#!/bin/sh\nexec /opt/audionodes/AudioNodes "$@"\n' > "$ROOT/usr/bin/audionodes"
printf '#!/bin/sh\n# Installs the offline speech engine for the current user (see /usr/share/doc/audionodes/README.md).\nexec bash /opt/audionodes/engine/setup.sh "$@"\n' > "$ROOT/usr/bin/audionodes-speech-setup"
cat > "$ROOT/usr/share/applications/audionodes.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Audio Nodes
Comment=$SUMMARY
Exec=audionodes
Icon=audionodes
Terminal=false
Categories=AudioVideo;Audio;
EOF
for s in 16 24 32 48 64 128 256 512; do install -Dm644 "../icon/linux/$s.png" "$ROOT/usr/share/icons/hicolor/${s}x${s}/apps/audionodes.png"; done
cp README.md "$ROOT/usr/share/doc/audionodes/README.md"
cp ../LICENSE "$ROOT/usr/share/doc/audionodes/LICENSE"
# file modes by hand: sources kept on a Windows drive arrive with everything executable
find "$ROOT" -type d -exec chmod 755 {} +
find "$ROOT" -type f -exec chmod 644 {} +
chmod 755 "$APP/AudioNodes" "$APP/engine/setup.sh" "$ROOT/usr/bin/audionodes" "$ROOT/usr/bin/audionodes-speech-setup"
[ -f "$APP/createdump" ] && chmod 755 "$APP/createdump"

if [ "$ARCH_ONLY" = 0 ]; then
# ---------------------------------------------------------------- .deb
DEB="$WORK/deb"; mkdir -p "$DEB/DEBIAN"; cp -a "$ROOT/." "$DEB/"
cat > "$DEB/DEBIAN/control" <<EOF
Package: audionodes
Version: $VERSION
Architecture: $DEBARCH
Maintainer: $MAINTAINER
Section: sound
Priority: optional
Installed-Size: $(du -sk "$ROOT" | cut -f1)
Homepage: $HOMEPAGE
Replaces: apptomic
Conflicts: apptomic
Provides: apptomic
Depends: libc6, libgcc-s1, libstdc++6, libicu78 | libicu77 | libicu76 | libicu75 | libicu74 | libicu72 | libicu71 | libicu70, libfontconfig1, libfreetype6, libx11-6, libice6, libsm6, libxrandr2, libxi6, libxcursor1, libxext6, libpulse0, pulseaudio-utils, pipewire, pipewire-bin, pipewire-pulse, wireplumber, ffmpeg, espeak-ng
Recommends: gstreamer1.0-tools, gstreamer1.0-plugins-base, gstreamer1.0-plugins-good, gstreamer1.0-pipewire, xdg-desktop-portal, yt-dlp
Suggests: wtype, ydotool, xdotool, x11-xserver-utils, wmctrl, v4l2loopback-dkms, python3-venv, curl
Description: $SUMMARY
 A node editor for sound: pick an app, your microphone, a file or the screen, process it,
 and send it into calls as if it were a microphone or a camera. Everything runs locally.
EOF
dpkg-deb --root-owner-group --build "$DEB" "dist/audionodes_${VERSION}_${DEBARCH}.deb" >/dev/null

# ---------------------------------------------------------------- .rpm
RPM="$WORK/rpm"; mkdir -p "$RPM/SPECS"
cat > "$RPM/SPECS/audionodes.spec" <<EOF
Name:           audionodes
Version:        $VERSION
Release:        1
Summary:        $SUMMARY
License:        GPL-3.0-or-later
URL:            $HOMEPAGE
AutoReqProv:    no
# the program used to be called App to Mic (package "apptomic"): this one takes its place
Obsoletes:      apptomic < $VERSION
Provides:       apptomic = $VERSION
Requires:       glibc, libgcc, libstdc++, libicu, fontconfig, freetype, libX11, libICE, libSM, libXrandr, libXi, libXcursor, libXext
Requires:       pulseaudio-libs, pulseaudio-utils, pipewire, pipewire-utils, pipewire-pulseaudio, wireplumber, /usr/bin/ffmpeg, espeak-ng
Recommends:     gstreamer1, gstreamer1-plugins-base, gstreamer1-plugins-good, pipewire-gstreamer, xdg-desktop-portal, yt-dlp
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
/opt/audionodes
/usr/bin/audionodes
/usr/bin/audionodes-speech-setup
/usr/share/applications/audionodes.desktop
/usr/share/icons/hicolor/*/apps/audionodes.png
/usr/share/doc/audionodes
EOF
# format 4: readable by every rpm in use (a newer rpmbuild would otherwise write format 6)
# (no BuildArch in the spec: with one, rpmbuild refuses to pack for another processor than its own; --target says it)
rpmbuild -bb --quiet --target "$RPMARCH-linux" --define "_topdir $RPM" --define "_rpmdir $RPM/out" --define "_rpmformat 4" "$RPM/SPECS/audionodes.spec"
cp "$RPM/out/$RPMARCH/audionodes-${VERSION}-1.$RPMARCH.rpm" dist/

# ---------------------------------------------------------------- .tar.gz
TAR="$WORK/tar/AudioNodes"; mkdir -p "$TAR"; cp -a "$APP/." "$TAR/"
cp README.md ../LICENSE "$TAR/"
tar -C "$WORK/tar" --owner=0 --group=0 -czf "$TARBALL" AudioNodes
fi

# ---------------------------------------------------------------- Arch package
if ! command -v makepkg >/dev/null 2>&1; then
    echo "No makepkg here, so no Arch package (it is built on Arch)."
elif [ "$(id -u)" = 0 ]; then
    echo "makepkg refuses to run as root, so no Arch package."
else
    ARCHDIR="$WORK/arch"; mkdir -p "$ARCHDIR"
    cat > "$ARCHDIR/PKGBUILD" <<EOF
pkgname=audionodes
pkgver=$VERSION
pkgrel=1
pkgdesc="$SUMMARY"
arch=('$PACARCH')
url="$HOMEPAGE"
license=('GPL-3.0-or-later')
replaces=('apptomic')
conflicts=('apptomic')
provides=('apptomic')
depends=('glibc' 'gcc-libs' 'icu' 'fontconfig' 'freetype2' 'libx11' 'libice' 'libsm' 'libxrandr' 'libxi' 'libxcursor' 'libxext'
         'libpulse' 'pipewire' 'pipewire-pulse' 'wireplumber' 'ffmpeg' 'espeak-ng')
optdepends=('gst-plugin-pipewire: screen capture on Wayland'
            'gst-plugins-base: screen capture on Wayland'
            'gst-plugins-good: screen capture on Wayland'
            'xdg-desktop-portal: screen capture on Wayland'
            'yt-dlp: the YouTube node'
            'wtype: typing recognised speech into other programs on Wayland'
            'xdotool: typing recognised speech into other programs on X11'
            'xorg-xrandr: screen capture on X11'
            'wmctrl: window capture on X11'
            'v4l2loopback-dkms: the virtual camera'
            'python: speech engine setup'
            'uv: speech engine setup with its own Python')
options=('!strip' '!debug')

package() {
    cp -a "$ROOT/." "\$pkgdir/"
    install -Dm644 "$PWD/../LICENSE" "\$pkgdir/usr/share/licenses/audionodes/LICENSE"
}
EOF
    HERE="$PWD"
    # makepkg packs for the processor its configuration names: a copy that names this one
    sed -e "s/^CARCH=.*/CARCH=\"$PACARCH\"/" -e "s/^CHOST=.*/CHOST=\"$PACARCH-unknown-linux-gnu\"/" /etc/makepkg.conf > "$WORK/makepkg.conf"
    (cd "$ARCHDIR" && PKGDEST="$HERE/dist" PKGEXT=.pkg.tar.zst makepkg --config "$WORK/makepkg.conf" -f --nodeps >/dev/null)
fi
rm -rf "$WORK"
}

for A in ${ARCHES:-x64 arm64 arm}; do pack "$A"; done

echo "Packages:"; ls -l dist | tail -n +2
