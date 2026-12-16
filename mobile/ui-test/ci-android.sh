#!/bin/sh
# Runs in CI once the emulator is up: the car stand in the background, the test, the stand's end.
#   ci-android.sh <work directory of the stand> <folder for pictures>
set -e
here="$(cd "$(dirname "$0")" && pwd)"
"$here/../car-stand/run.sh" "$1" > "$1.log" 2>&1 &
stand=$!
for i in $(seq 60); do grep -q "control loop started" "$1.log" 2>/dev/null && break; sleep 1; done
status=0
python3 "$here/android.py" out/RumiCarDriveManager-android.apk "$1" "$2" || status=1
kill "$stand" || true
[ "$status" = 0 ] || tail -60 "$1.log"
exit "$status"
