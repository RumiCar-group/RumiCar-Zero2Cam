#!/bin/sh
# The application on the iPhone simulator against the car stand on the same Mac.
#   ci-ios.sh <the .app folder> <work directory of the stand> <folder for pictures>
set -e
here="$(cd "$(dirname "$0")" && pwd)"
mkdir -p "$3"
"$here/../car-stand/run.sh" --build-only "$2"
device="$(xcrun simctl list devices available -j | python3 -c '
import json, sys
all = [d for r, ds in sorted(json.load(sys.stdin)["devices"].items()) if "iOS" in r for d in ds if d["name"].startswith("iPhone 1")]
all.sort(key=lambda d: ("Pro" in d["name"], "Max" in d["name"]))
print(all[0]["udid"])')"
# Each step with a limit in seconds: a simulator on a busy runner sometimes does not answer at all.
limited() { perl -e 'alarm shift; exec @ARGV or die' "$@"; }
step() { echo "--- $(date -u +%T) $*"; }
step "boot"
limited 120 xcrun simctl boot "$device" || true
# The first start of a simulator prepares its data: minutes on a slow runner.
limited 1200 xcrun simctl bootstatus "$device" -b | tail -3 || { echo "the simulator does not start"; exit 1; }
step "install"
installed=""
for try in 1 2; do
  limited 300 xcrun simctl install "$device" "$1" && { installed=1; break; }
  step "the simulator does not answer: started again"
  limited 60 xcrun simctl shutdown "$device" || true
  limited 120 xcrun simctl boot "$device" || true
  limited 600 xcrun simctl bootstatus "$device" -b | tail -3 || true
done
[ -n "$installed" ] || { echo "the application cannot be installed"; exit 1; }
# The car only now: the first start of a simulator takes all the Mac has.
RUMICAR_STAND_SLOW=1 "$here/../car-stand/run.sh" "$2" > "$2.log" 2>&1 &
stand=$!
for i in $(seq 240); do
  grep -q "control loop started" "$2.log" 2>/dev/null && break
  kill -0 "$stand" 2>/dev/null || { tail -80 "$2.log"; exit 1; }
  sleep 1
done
# Once by itself: what the application writes when it starts, and a picture.
limited 40 xcrun simctl launch --console-pty --terminate-running-process "$device" com.rumicar.drivemanager > "$2-launch.log" 2>&1 < /dev/null &
sleep 35
limited 30 xcrun simctl io "$device" screenshot "$3/00-launch.png" || true
step "launch"; tail -40 "$2-launch.log"
(cd "$here/ios" && xcodegen -q)
for try in 1 2; do
  step "test, try $try"
  status=0
  TEST_RUNNER_STAND="$2" TEST_RUNNER_PICTURES="$3" limited 600 xcodebuild test -project "$here/ios/DriveUITest.xcodeproj" -scheme DriveUITest \
    -destination "id=$device" -derivedDataPath "$2-xcode" > "$2-test.log" 2>&1 || status=$?
  # Again only when Xcode did not come to an end (142 = the limit) or did not see the simulator yet (70); a failed check is a failure.
  [ "$status" = 142 ] || [ "$status" = 70 ] || break
  tail -20 "$2-test.log"
done
step "result $status"
grep -E "^(OK|FAIL|all checks|     press|       [0-9])|error:|Test Case|Failing" "$2-test.log" || true
if [ "$status" != 0 ]; then
  tail -60 "$2-test.log"
  echo "--- crash reports"
  find ~/Library/Logs/DiagnosticReports -iname '*rumicar*' -exec head -c 9000 {} \; 2>/dev/null || true
  limited 120 xcrun simctl spawn "$device" log show --last 5m --predicate 'process CONTAINS "RumiCar"' --style compact 2>/dev/null | grep -iE "exception|fatal|error" | tail -40 || true
  echo "--- car"
  tail -40 "$2.log"
fi
kill "$stand" || true
exit "$status"
