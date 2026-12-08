#!/bin/bash
# Installs dist/PCMicrophone.driver into /Library/Audio/Plug-Ins/HAL and restarts Core Audio.
# macOS shows its own password dialog; audio drops out for a second while Core Audio restarts.
# Pass --uninstall to remove the driver instead.
set -euo pipefail
cd "$(dirname "$0")"
ROOT="$(cd ../.. && pwd)"
SRC="$ROOT/dist/PCMicrophone.driver"
DEST="/Library/Audio/Plug-Ins/HAL/PCMicrophone.driver"

if [ "${1:-}" = "--uninstall" ]; then
  osascript - "$DEST" <<'APPLESCRIPT'
on run argv
  set dest to item 1 of argv
  do shell script "rm -rf " & quoted form of dest & " && (launchctl kickstart -k system/com.apple.audio.coreaudiod || killall coreaudiod)" with administrator privileges with prompt "GuluGuluStream wants to remove the PC Microphone audio driver."
end run
APPLESCRIPT
  echo "Removed $DEST"
  exit 0
fi

[ -d "$SRC" ] || { echo "Build it first: mac/driver/build-driver.sh"; exit 1; }
osascript - "$SRC" "$DEST" <<'APPLESCRIPT'
on run argv
  set src to item 1 of argv
  set dest to item 2 of argv
  do shell script "mkdir -p /Library/Audio/Plug-Ins/HAL && rm -rf " & quoted form of dest & " && cp -R " & quoted form of src & " " & quoted form of dest & " && chown -R root:wheel " & quoted form of dest & " && (launchctl kickstart -k system/com.apple.audio.coreaudiod || killall coreaudiod)" with administrator privileges with prompt "GuluGuluStream wants to install the PC Microphone audio driver."
end run
APPLESCRIPT
echo "Installed $DEST"
