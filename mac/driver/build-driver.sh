#!/bin/bash
# Builds dist/PCMicrophone.driver: a virtual microphone for macOS, made from the open-source
# BlackHole driver (GPL-3.0, see BlackHole/SOURCE.txt) configured at build time:
#   "PC Microphone"       visible, input only: pick this as the mic in any app
#   "PC Microphone Feed"  hidden, output only: GuluGuluStream writes the PC's mic audio here
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(cd ../.. && pwd)"
OUT="$ROOT/dist/PCMicrophone.driver"

rm -rf "$OUT"
mkdir -p "$OUT/Contents/MacOS" "$OUT/Contents/Resources"

clang -bundle -O2 -w -arch arm64 -arch x86_64 -mmacosx-version-min=12.0 \
  -DkDriver_Name='"PCMicrophone"' \
  -DkPlugIn_BundleID='"com.gulugulustream.pcmicrophone"' \
  -DkHas_Driver_Name_Format=0 \
  -DkDevice_Name='"PC Microphone"' \
  -DkDevice2_Name='"PC Microphone Feed"' \
  -DkDevice_HasInput=1 -DkDevice_HasOutput=0 \
  -DkDevice2_HasInput=0 -DkDevice2_HasOutput=1 \
  -DkDevice2_IsHidden=1 \
  -DkManufacturer_Name='"GuluGuluStream"' \
  -DkNumber_Of_Channels=2 \
  -DkCanBeDefaultSystemDevice=0 \
  -DkPlugIn_Icon='"PCMicrophone.icns"' \
  -framework CoreAudio -framework CoreFoundation -framework Accelerate \
  BlackHole/BlackHole.c -o "$OUT/Contents/MacOS/PCMicrophone"

# BlackHole's name and artwork are its authors' trademarks and may not be used for other builds, so the
# driver uses GuluGuluStream's own icon.
cp ../AppIcon.icns "$OUT/Contents/Resources/PCMicrophone.icns"
cat > "$OUT/Contents/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleDevelopmentRegion</key>
	<string>English</string>
	<key>CFBundleExecutable</key>
	<string>PCMicrophone</string>
	<key>CFBundleIdentifier</key>
	<string>com.gulugulustream.pcmicrophone</string>
	<key>CFBundleInfoDictionaryVersion</key>
	<string>6.0</string>
	<key>CFBundleName</key>
	<string>PCMicrophone</string>
	<key>CFBundlePackageType</key>
	<string>BNDL</string>
	<key>CFBundleShortVersionString</key>
	<string>1.0</string>
	<key>CFBundleSignature</key>
	<string>????</string>
	<key>CFBundleVersion</key>
	<string>1</string>
	<key>CFPlugInFactories</key>
	<dict>
		<key>7467040A-4877-4F75-B7E3-FB07781CBEBD</key>
		<string>BlackHole_Create</string>
	</dict>
	<key>CFPlugInTypes</key>
	<dict>
		<key>443ABAB8-E7B3-491A-B985-BEB9187030DB</key>
		<array>
			<string>7467040A-4877-4F75-B7E3-FB07781CBEBD</string>
		</array>
	</dict>
</dict>
</plist>
PLIST
codesign --force --sign - "$OUT"
echo "Built $OUT"
