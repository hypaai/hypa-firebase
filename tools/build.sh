#!/usr/bin/env bash
# Builds Hypa Stories without opening the editor: tools/build.sh quest|android|ios|ios-sim|web. Output: Builds/<Target>.
# HYPA_DEV=1 makes a development build (ios-sim always is one).
# Close the project in the Unity editor first (one editor per project). Set UNITY=/path/to/Unity to pick the editor.
#
# iOS straight onto a phone (Unity build, then Xcode compiles and signs, then install and launch):
#   tools/build.sh ios --device "Joshua iPhone" --team ABCDE12345
#   HYPA_IOS_TEAM=ABCDE12345 tools/build.sh ios --device 00008101-0005…   (a name or a UDID from `xcrun devicectl list devices`)
#   tools/build.sh ios --device "Joshua iPhone" --skip-unity              (re-sign and install the last Unity build)
# The phone must be connected, unlocked and trusting this Mac. A free (Personal) team signs for 7 days and allows 3 apps per phone.
set -euo pipefail
cd "$(dirname "$0")/.."

usage() { echo "usage: tools/build.sh quest|android|ios|ios-sim|web  [ios: --device <name|udid> [--team <id>] [--skip-unity]]" >&2; exit 2; }
target=${1:-}
[ $# -gt 0 ] && shift
device="" team=${HYPA_IOS_TEAM:-} skip_unity=0
while [ $# -gt 0 ]; do
  case $1 in
    --device) [ $# -ge 2 ] || usage; device=$2; shift 2 ;;
    --team) [ $# -ge 2 ] || usage; team=$2; shift 2 ;;
    --skip-unity) skip_unity=1; shift ;;
    *) usage ;;
  esac
done
case $target in
  quest|android) bt=Android ;;
  ios|ios-sim) bt=iOS ;;
  web) bt=WebGL ;;
  *) usage ;;
esac
if [ -n "$device" ] && [ "$target" != ios ]; then echo "--device is for ios only (Android and Quest: adb install the built APK)." >&2; exit 2; fi
if [ "$skip_unity" = 1 ] && [ -z "$device" ]; then echo "--skip-unity goes with --device." >&2; exit 2; fi

# ---------- the phone, checked first so a locked or missing phone does not cost a build ----------
udid=""
if [ -n "$device" ]; then
  [ -n "$team" ] || { echo "Signing needs an Apple team id: --team <id> or HYPA_IOS_TEAM (see Xcode > Settings > Accounts)." >&2; exit 2; }
  command -v xcrun >/dev/null || { echo "xcrun not found: installing on an iPhone needs Xcode." >&2; exit 1; }
  devices_json=$(mktemp)
  trap 'rm -f "$devices_json"' EXIT
  xcrun devicectl list devices --json-output "$devices_json" >/dev/null 2>&1 || { echo "Could not list devices (xcrun devicectl)." >&2; exit 1; }
  # name or UDID -> UDID
  udid=$(python3 -I - "$devices_json" "$device" <<'PY'
import json, sys
data = json.load(open(sys.argv[1]))
want = sys.argv[2].strip().lower()
for d in data.get("result", {}).get("devices", []):
    udid = d.get("hardwareProperties", {}).get("udid", "")
    if want in (d.get("deviceProperties", {}).get("name", "").lower(), udid.lower(), d.get("identifier", "").lower()):
        print(udid)
        break
PY
)
  if [ -z "$udid" ]; then echo "No device called \"$device\". Devices this Mac knows:" >&2; xcrun devicectl list devices >&2 || true; exit 1; fi
  # The listing's "available" is not enough (the tunnel opens only when used): ask the phone something small.
  if ! xcrun devicectl --timeout 30 device info details --device "$udid" > /dev/null 2>&1; then
    echo "\"$device\" is not reachable right now. Connect it (a cable is surest), unlock it, keep the screen on, trust this Mac, then run again." >&2
    exit 1
  fi
  echo "Device: $device ($udid)"
fi

# ---------- Unity ----------
if [ "$skip_unity" = 0 ]; then
  ver=$(sed -n 's/^m_EditorVersion: //p' ProjectSettings/ProjectVersion.txt)
  unity=${UNITY:-}
  for c in \
    "/Applications/Unity/Hub/Editor/$ver/Unity.app/Contents/MacOS/Unity" \
    "$HOME/Applications/Unity/Hub/Editor/$ver/Unity.app/Contents/MacOS/Unity" \
    "C:/Program Files/Unity/Hub/Editor/$ver/Editor/Unity.exe" \
    "$HOME/Unity/Hub/Editor/$ver/Editor/Unity"; do
    if [ -z "$unity" ] && [ -x "$c" ]; then unity=$c; fi
  done
  [ -n "$unity" ] || { echo "Unity $ver not found; set UNITY=/path/to/Unity" >&2; exit 1; }
  if [ "$target" = web ]; then
    if [ -f tools/web/package-lock.json ]; then npm --prefix tools/web ci
    else npm --prefix tools/web install; fi
  fi
  mkdir -p Logs
  log="Logs/build-$target.log"
  : > "$log" # A previous successful build must not mask a failure on this run.
  # Unity can abort while shutting down after a good build ("Abort trap: 6"), so the result comes from the build's own log line.
  # The subshell keeps the shell's report of that crash off the screen; it says nothing about the build.
  ( "$unity" -batchmode -projectPath . -buildTarget "$bt" \
    -executeMethod HypaCore.EditorTools.HypaBuild.FromCommandLine -hypaTarget "$target" -logFile "$log" ) 2>/dev/null || true
  grep -E "^Hypa: .* build |error CS" "$log" | sort -u
  grep -q "^Hypa: .* build Succeeded" "$log"
fi

[ -n "$device" ] || exit 0

# ---------- Xcode: compile and sign ----------
project="Builds/iOS/Unity-iPhone.xcodeproj"
[ -d "$project" ] || { echo "No Xcode project at $project: run without --skip-unity first." >&2; exit 1; }
derived="Builds/iOS-DerivedData"
xlog="Logs/build-ios-xcode.log"
echo "Xcode: compiling and signing with team $team (log: $xlog)…"
if ! xcodebuild -project "$project" -scheme Unity-iPhone -configuration Release -destination "id=$udid" \
    -derivedDataPath "$derived" -allowProvisioningUpdates DEVELOPMENT_TEAM="$team" CODE_SIGN_STYLE=Automatic build > "$xlog" 2>&1; then
  grep -E "error:" "$xlog" | sort -u | head -15 >&2
  echo "Xcode build failed: see $xlog" >&2
  exit 1
fi
app=$(ls -d "$derived"/Build/Products/Release-iphoneos/*.app 2>/dev/null | head -1)
[ -n "$app" ] || { echo "Xcode said it built, but no .app was found under $derived." >&2; exit 1; }
bundle=$(/usr/libexec/PlistBuddy -c "Print :CFBundleIdentifier" "$app/Info.plist")
echo "Xcode: signed $bundle"

# ---------- install and launch ----------
ilog="Logs/build-ios-install.log"
if ! xcrun devicectl device install app --device "$udid" "$app" > "$ilog" 2>&1; then
  if grep -q "maximum number of installed apps using a free developer profile" "$ilog"; then
    echo "The phone already has the 3 apps a free team allows. Remove one of these, then run again with --skip-unity:" >&2
    grep -oE '"[A-Z0-9]{10}\.[^"]+"' "$ilog" | sort -u >&2
  else
    grep -E "ERROR|Reason|reason" "$ilog" | head -6 >&2
  fi
  echo "Install failed: see $ilog" >&2
  exit 1
fi
echo "Installed on $device."
if xcrun devicectl device process launch --device "$udid" --terminate-existing "$bundle" > /dev/null 2>&1; then
  echo "Launched $bundle."
else
  echo "Installed, but iOS would not launch it now (is the phone locked?). Open Hypa Stories on the phone."
fi
