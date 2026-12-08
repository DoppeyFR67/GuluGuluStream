#!/bin/bash
# Builds dist/GuluGuluStream.app (macOS 14.2+, Apple silicon + Intel).
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(cd .. && pwd)"
APP="$ROOT/dist/GuluGuluStream.app"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

for arch in arm64 x86_64; do
  swiftc -O -swift-version 5 -target "$arch-apple-macos14.2" \
    -framework AppKit -framework CoreAudio -framework AudioToolbox -framework ServiceManagement \
    Sources/*.swift -o "$TMP/GuluGuluStream-$arch"
done

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
lipo -create "$TMP/GuluGuluStream-arm64" "$TMP/GuluGuluStream-x86_64" -output "$APP/Contents/MacOS/GuluGuluStream"
cp Info.plist "$APP/Contents/Info.plist"
cp AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"   # drawn by icon/make-icon.swift
codesign --force --sign - --identifier com.gulugulustream.sender "$APP"
echo "Built $APP"
