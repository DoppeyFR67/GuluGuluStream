#!/bin/bash
# Builds dist/AudioStream.app (macOS 14.2+, Apple silicon + Intel).
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(cd .. && pwd)"
APP="$ROOT/dist/AudioStream.app"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

for arch in arm64 x86_64; do
  swiftc -O -swift-version 5 -target "$arch-apple-macos14.2" \
    -framework AppKit -framework CoreAudio -framework AudioToolbox -framework ServiceManagement \
    Sources/*.swift -o "$TMP/AudioStream-$arch"
done

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
lipo -create "$TMP/AudioStream-arm64" "$TMP/AudioStream-x86_64" -output "$APP/Contents/MacOS/AudioStream"
cp Info.plist "$APP/Contents/Info.plist"
cp AppIcon.icns "$APP/Contents/Resources/AppIcon.icns"   # drawn by icon/make-icon.swift
codesign --force --sign - --identifier com.audiostream.sender "$APP"
echo "Built $APP"
