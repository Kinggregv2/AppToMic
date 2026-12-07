#!/usr/bin/env bash
# Builds AppToMic for Linux.   Needs the .NET SDK:  sudo pacman -S --needed dotnet-sdk
#
#   bash build.sh             build into ./publish   (run it with ./publish/AppToMic)
#   bash build.sh --install   also copy it to ~/.local/share/AppToMic/app and add it to the desktop's app menu
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

dotnet publish -c Release -o publish
chmod +x publish/AppToMic publish/engine/setup.sh 2>/dev/null || true
echo "Built: $(pwd)/publish/AppToMic"

if [ "${1:-}" = "--install" ]; then
    APP="${XDG_DATA_HOME:-$HOME/.local/share}/AppToMic/app"
    rm -rf "$APP"; mkdir -p "$APP"
    cp -r publish/. "$APP/"
    mkdir -p "${XDG_DATA_HOME:-$HOME/.local/share}/applications"
    cat > "${XDG_DATA_HOME:-$HOME/.local/share}/applications/apptomic.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=App to Mic
Comment=Route app audio and your microphone into a virtual microphone
Exec=$APP/AppToMic
Terminal=false
Categories=AudioVideo;Audio;
EOF
    echo "Installed: $APP/AppToMic (also in the app menu as \"App to Mic\")"
fi
