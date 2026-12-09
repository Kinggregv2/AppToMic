#!/usr/bin/env bash
# Builds AudioNodes for Linux.   Needs the .NET SDK:  sudo pacman -S --needed dotnet-sdk
#
#   bash build.sh             build into ./publish   (run it with ./publish/AudioNodes)
#   bash build.sh --install   also copy it to ~/.local/share/AudioNodes/app and add it to the desktop's app menu
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

dotnet publish -c Release -o publish
chmod +x publish/AudioNodes publish/engine/setup.sh 2>/dev/null || true
echo "Built: $(pwd)/publish/AudioNodes"

if [ "${1:-}" = "--install" ]; then
    APP="${XDG_DATA_HOME:-$HOME/.local/share}/AudioNodes/app"
    rm -rf "$APP"; mkdir -p "$APP"
    cp -r publish/. "$APP/"
    mkdir -p "${XDG_DATA_HOME:-$HOME/.local/share}/applications"
    cat > "${XDG_DATA_HOME:-$HOME/.local/share}/applications/audionodes.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Audio Nodes
Comment=Route app audio and your microphone into a virtual microphone
Exec=$APP/AudioNodes
Icon=$APP/icon.png
Terminal=false
Categories=AudioVideo;Audio;
EOF
    echo "Installed: $APP/AudioNodes (also in the app menu as \"Audio Nodes\")"
fi
