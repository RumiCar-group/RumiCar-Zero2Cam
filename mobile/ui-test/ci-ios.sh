#!/bin/sh
# The application on the iPhone simulator against the car stand on the same Mac.
#   ci-ios.sh <the .app folder> <work directory of the stand> <folder for pictures>
set -e
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$3"
RUMICAR_STAND_SLOW=1 "$here/../car-stand/run.sh" "$2" > "$2.log" 2>&1 &
stand=$!
for i in $(seq 240); do
  grep -q "control loop started" "$2.log" 2>/dev/null && break
  kill -0 "$stand" 2>/dev/null || { tail -80 "$2.log"; exit 1; }
  sleep 1
done
device="$(xcrun simctl list devices available -j | python3 -c '
import json, sys
all = [d for r, ds in sorted(json.load(sys.stdin)["devices"].items()) if "iOS" in r for d in ds if d["name"].startswith("iPhone 1")]
all.sort(key=lambda d: ("Pro" in d["name"], "Max" in d["name"]))
print(all[0]["udid"])')"
xcrun simctl boot "$device" || true
xcrun simctl bootstatus "$device" -b > /dev/null
xcrun simctl list devices | grep "$device"
xcrun simctl install "$device" "$1"
# Once by itself: what the application writes when it starts, and a picture.
timeout_launch() { xcrun simctl launch --console-pty --terminate-running-process "$device" com.rumicar.drivemanager > "$2-launch.log" 2>&1 & launch=$!; sleep 40; xcrun simctl io "$device" screenshot "$3/00-launch.png" || true; kill "$launch" 2>/dev/null || true; }
timeout_launch "$@"
echo "--- launch"; tail -40 "$2-launch.log"
(cd "$here/ios" && xcodegen -q)
status=0
TEST_RUNNER_STAND="$2" TEST_RUNNER_PICTURES="$3" xcodebuild test -project "$here/ios/DriveUITest.xcodeproj" -scheme DriveUITest \
  -destination "id=$device" -derivedDataPath "$2-xcode" > "$2-test.log" 2>&1 || status=1
grep -E "^(OK|FAIL|all checks)|error:|Test Case|Failing" "$2-test.log" || true
if [ "$status" != 0 ]; then
  tail -60 "$2-test.log"
  echo "--- crash reports"
  find ~/Library/Logs/DiagnosticReports -iname '*rumicar*' -exec head -c 9000 {} \; 2>/dev/null || true
  xcrun simctl spawn "$device" log show --last 5m --predicate 'process CONTAINS "RumiCar"' --style compact 2>/dev/null | grep -iE "exception|fatal|error" | tail -40 || true
  echo "--- car"
  tail -40 "$2.log"
fi
kill "$stand" || true
exit "$status"
