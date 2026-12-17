#!/bin/sh
# Builds the car stand and runs it in the foreground (Ctrl+C or SIGTERM ends it
# through the core's own shutdown).  Nothing outside the work directory is used.
#   run.sh [--build-only] [work directory, default: ./build]
# RUMICAR_STAND_SLOW=1: longer limits in core.json, for a computer too busy for the car's (a CI Mac with a simulator).
# Needs: cmake, g++, python3, nlohmann-json3-dev, libssl-dev, libturbojpeg0-dev
# (on a Mac: brew install cmake nlohmann-json openssl@3 jpeg-turbo pkgconf).
set -e
here="$(cd "$(dirname "$0")" && pwd)"
car="$here/../../car"
only=""
[ "$1" = "--build-only" ] && { only=1; shift; }
work="${1:-$here/build}"
mkdir -p "$work"
work="$(cd "$work" && pwd)"

cmake -S "$here" -B "$work/core" > "$work/cmake-core.log" 2>&1 || { cat "$work/cmake-core.log"; exit 1; }
cmake --build "$work/core" -j > "$work/build-core.log" 2>&1 || { cat "$work/build-core.log"; exit 1; }
# The logics as shipped (with their manifests), from the car's own build.
targets=""
flags=""
if [ "$(uname)" = Darwin ]; then
  targets="--target tof_drive_manifest cam_drive_manifest"   # py_drive is Linux only
  flags="-w"                                                 # the warnings of the Mac's compiler are not the car's
fi
cmake -S "$car" -B "$work/logic" -DRUMICAR_BUILD_CORE=OFF -DRUMICAR_BUILD_TESTS=OFF -DCMAKE_CXX_FLAGS="$flags" > "$work/cmake-logic.log" 2>&1 || { cat "$work/cmake-logic.log"; exit 1; }
cmake --build "$work/logic" $targets -j > "$work/build-logic.log" 2>&1 || { cat "$work/build-logic.log"; exit 1; }

# The state directory as the package's postinst makes it, with a camera pack
# (the detectors of the vision tests) next to the shipped packs.
state="$work/state"
rm -rf "$state" "$work/pwmchip"
mkdir -p "$state/logic" "$state/packs" "$state/current" "$state/previous" "$state/status"
cp -R "$work"/logic/logic/stage/* "$state/logic/"
pack() { python3 -c 'import json,sys; m=json.load(open(sys.argv[1]+"/manifest.json")); print(m["id"]+"-"+m["version"])' "$1"; }
for p in base cam-base py-sample; do cp -R "$car/packs/$p" "$state/packs/$(pack "$car/packs/$p")"; done
mkdir "$state/packs/stand-cam-0.1.0"
sed -e 's/"traffic_light_red"/"red_light"/' -e 's/"traffic_light_green"/"green_light"/' "$car/packs/cam-base/params.json" > "$state/packs/stand-cam-0.1.0/params.json"
cp "$car/tests/data/vision/pack.bin" "$state/packs/stand-cam-0.1.0/vision.bin"
python3 "$car/tools/make_manifest.py" pack "$state/packs/stand-cam-0.1.0" --id stand-cam --version 0.1.0 --logic cam_drive \
  --min-abi 5 --description "試験台用：画像処理の試験データの検出器" --capability walls --capability traffic_light > /dev/null
ln -s "../logic/$(basename "$state"/logic/cam_drive-*)" "$state/current/logic"
ln -s "../packs/stand-cam-0.1.0" "$state/current/pack"
for n in 0 1; do
  mkdir -p "$work/pwmchip/pwm$n"
  for f in enable duty_cycle period; do echo 0 > "$work/pwmchip/pwm$n/$f"; done
done
python3 - "$car/deploy/core.json" "$work" <<'PY'
import json, os, sys
cfg = json.load(open(sys.argv[1]))
work = sys.argv[2]
cfg["paths"]["state_dir"] = work + "/state"
cfg["pwm"]["chip"] = work + "/pwmchip"
cfg["network"]["ap_connection"] = ""
if os.environ.get("RUMICAR_STAND_SLOW"):
    cfg["watchdog_ms"] = 2000
    cfg["network"]["heartbeat_timeout_ms"] = 5000
    cfg["network"]["client_timeout_ms"] = 15000
    cfg["camera"]["fps"] = 5
cfg["power"]["throttled_path"] = work + "/throttled"
json.dump(cfg, open(work + "/core.json", "w"), indent=2)
open(work + "/throttled", "w").write("0\n")
PY
[ -n "$only" ] && exit 0
export RUMICAR_STAND_IMAGE="$car/tests/data/vision/frame.ppm"
exec "$work/core/rumicar-core-stand" "$work/core.json"
