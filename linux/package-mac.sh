#!/usr/bin/env bash
# Builds the macOS app into ./dist, one download per kind of Mac:
#   AudioNodes-<version>-macos-arm64.zip   Apple Silicon (M1, M2, M3, M4 …)
#   AudioNodes-<version>-macos-x64.zip     Intel Macs
# Each holds "Audio Nodes.app" with its own .NET, so nothing has to be installed to run it (BlackHole is needed for
# the virtual microphone, ffmpeg for screen/camera/video; see README.md).
#
#   bash package-mac.sh [version]          (default version: 1.0.0)
#
# Needs the .NET SDK. Run on a Mac, the app gets an ad-hoc signature (free, no Apple account): it runs on Apple
# Silicon, and people open it the first time with System Settings → Privacy & Security → Open Anyway.
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"

VERSION="${1:-1.0.0}"
NAME="Audio Nodes"
WORK="$(mktemp -d)"; trap 'rm -rf "$WORK"' EXIT
mkdir -p dist

for ARCH in arm64 x64; do
    APP="$WORK/$ARCH/$NAME.app"
    mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
    dotnet publish -c Release -r "osx-$ARCH" --self-contained true -p:DebugType=none -o "$APP/Contents/MacOS"

    cat > "$APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleName</key><string>$NAME</string>
    <key>CFBundleDisplayName</key><string>$NAME</string>
    <key>CFBundleIdentifier</key><string>io.github.kinggregv2.apptomic</string>
    <key>CFBundleExecutable</key><string>AudioNodes</string>
    <key>CFBundleIconFile</key><string>AudioNodes</string>
    <key>CFBundlePackageType</key><string>APPL</string>
    <key>CFBundleVersion</key><string>$VERSION</string>
    <key>CFBundleShortVersionString</key><string>$VERSION</string>
    <key>LSMinimumSystemVersion</key><string>14.0</string>
    <key>NSHighResolutionCapable</key><true/>
    <key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
    <key>NSMicrophoneUsageDescription</key><string>Audio Nodes processes your microphone and sends it to other apps.</string>
    <key>NSAudioCaptureUsageDescription</key><string>Audio Nodes records the sound of the apps you pick in "App audio".</string>
    <key>NSCameraUsageDescription</key><string>Audio Nodes shows your camera in the "Camera" node.</string>
    <key>NSAppleEventsUsageDescription</key><string>Audio Nodes types recognised speech into the app in front when you ask it to.</string>
</dict>
</plist>
EOF
    chmod 755 "$APP/Contents/MacOS/AudioNodes" "$APP/Contents/MacOS/engine/setup.sh"
    cp ../LICENSE README.md "$APP/Contents/Resources/" 2>/dev/null || true
    cp ../icon/AudioNodes.icns "$APP/Contents/Resources/AudioNodes.icns"

    OUT="dist/AudioNodes-${VERSION}-macos-${ARCH}.zip"
    rm -f "$OUT"
    if command -v codesign >/dev/null 2>&1; then
        # ad-hoc: every file in Contents/MacOS signed on its own (the .NET files that aren't code too, or the app's
        # signature counts them as unsigned parts), then the app itself
        # Some .NET files come with Microsoft's signature on them, which codesign refuses to replace ("timestamps
        # differ … check your system clock"): each file's old signature is taken off first.
        # (the main program last, as part of the app: signing it on its own signs the whole app, which then finds
        # the files not signed yet)
        find "$APP/Contents/MacOS" -type f ! -path "$APP/Contents/MacOS/AudioNodes" -print0 | while IFS= read -r -d '' f; do codesign --remove-signature "$f" 2>/dev/null || true; codesign --force --timestamp=none -s - "$f"; done
        codesign --force --timestamp=none -s - "$APP"
        codesign --verify --verbose=1 "$APP"
        (cd "$WORK/$ARCH" && ditto -c -k --keepParent "$NAME.app" "$OLDPWD/$OUT")
    else
        echo "No codesign here (not a Mac): the app isn't signed and won't open on Apple Silicon as it is."
        (cd "$WORK/$ARCH" && zip -qry "$OLDPWD/$OUT" "$NAME.app")
    fi
    echo "Built: $OUT"
done
ls -l dist/*macos*
