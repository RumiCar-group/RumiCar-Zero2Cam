#!/usr/bin/env python3
"""The installed application on an Android device or emulator, operated by
touches as a user does, against the car stand (mobile/car-stand) on this
computer.  What the car does is read from the stand's PWM files.

  android.py <apk> <work directory of car-stand/run.sh> <folder for pictures> [car's address as the device sees it]

Needs adb on the PATH, and the stand running (car-stand/run.sh).  The default
address, 10.0.2.2, is this computer as an emulator sees it.
"""
import os
import re
import subprocess
import sys
import time
import xml.etree.ElementTree as ET

PACKAGE = "com.rumicar.drivemanager"
apk, work, pictures = sys.argv[1:4]
address = sys.argv[4] if len(sys.argv) > 4 else "10.0.2.2"
os.makedirs(pictures, exist_ok=True)
failures = []


def adb(*args, check=True, binary=False):
    r = subprocess.run(["adb", *args], capture_output=True, timeout=120)
    if check and r.returncode != 0:
        raise RuntimeError(f"adb {' '.join(args)}: {r.stderr.decode(errors='replace')}")
    return r.stdout if binary else r.stdout.decode(errors="replace")


def nodes():
    for _ in range(6):
        out = adb("exec-out", "uiautomator", "dump", "/dev/tty", check=False)
        if "<hierarchy" in out:
            return list(ET.fromstring(out[out.index("<hierarchy"):out.rindex("</hierarchy>") + 12]).iter("node"))
        time.sleep(1)
    raise RuntimeError("no screen contents: " + out[:300])


def find(name, wait=20):
    """The centre and bounds of an element by AutomationId or text."""
    until = time.time() + wait
    while True:
        seen = nodes()
        for n in seen:   # "... isn't responding" about another application, on a slow emulator: "Wait"
            if n.get("resource-id") == "android:id/aerr_wait" and "RumiCar" not in str([m.get("text") for m in seen]):
                tap_at(tuple(map(int, re.findall(r"\d+", n.get("bounds")))))
        for n in seen:
            if name in (n.get("resource-id", "").split("/")[-1], n.get("content-desc"), n.get("text")):
                x1, y1, x2, y2 = map(int, re.findall(r"\d+", n.get("bounds")))
                if x2 > x1 and y2 > y1:
                    return n, (x1, y1, x2, y2)
        if time.time() > until:
            raise RuntimeError(f"'{name}' is not on the screen: " + ", ".join(
                f"{n.get('resource-id')}|{n.get('content-desc')}|{n.get('text')}" for n in seen if n.get("resource-id") or n.get("text")))
        time.sleep(0.5)


def shown(name):
    """An element's text now, None while something covers the page (the system's dialog for the car's Wi-Fi: it has to go by itself)."""
    return next((n.get("text") for n in nodes() if n.get("resource-id", "").split("/")[-1] == name), None)


def tap(name):
    _, (x1, y1, x2, y2) = find(name)
    tap_at((x1, y1, x2, y2))


def tap_at(bounds):
    x1, y1, x2, y2 = bounds
    adb("shell", "input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))


def picture(name):
    with open(os.path.join(pictures, name + ".png"), "wb") as f:
        f.write(adb("exec-out", "screencap", "-p", binary=True))


def duty(channel):
    d = os.path.join(work, "pwmchip", f"pwm{channel}")
    for _ in range(1000):
        try:
            return int(open(d + "/duty_cycle").read()) / int(open(d + "/period").read())
        except (ValueError, ZeroDivisionError):
            time.sleep(0.002)
    raise RuntimeError("cannot read the PWM files")


def drive():
    return duty(0) - duty(1)


def check(what, condition, wait=5.0):
    start = time.time()
    while True:
        if condition():
            print(f"OK   {what} ({time.time() - start:.2f} s)", flush=True)
            return
        if time.time() - start > wait:
            print(f"FAIL {what} (drive {drive():.2f})", flush=True)
            failures.append(what)
            return
        time.sleep(0.02)


def steady(want, readings=25):
    """The motors have this duty and keep it for half a second: not the start kick (20 ms at up to the limit)."""
    for _ in range(readings):
        if abs(drive() - want) > 0.02:   # the page may move by some pixels
            return False
        time.sleep(0.02)
    return True


def touch(action, x, y):
    adb("shell", "input", "motionevent", action, str(int(x)), str(int(y)))


def pick_download(name):
    """The system's file picker: the file in the Download folder."""
    for _ in range(3):
        try:
            _, bounds = find(name, wait=6)
            tap_at(bounds)
            return
        except RuntimeError:
            picture("13b-picker")
            tap("Show roots")   # the picker opened another place: its menu, then Downloads
            tap("Downloads")
    raise RuntimeError(name + " is not in the file picker")


def wifi_ready():
    """An emulator's Wi-Fi sometimes does not come up, or loses its address: switched off and on until this computer answers over it."""
    for attempt in range(20):
        if " 0% packet loss" in adb("shell", "ping", "-c", "2", "-W", "2", "-I", "wlan0", "10.0.2.2", check=False):
            return
        if attempt % 5 == 4:
            adb("shell", "svc", "wifi", "disable")
            time.sleep(3)
        adb("shell", "svc", "wifi", "enable")
        time.sleep(3)
        if attempt % 5 == 3:   # as a user who picks it in the settings
            adb("shell", "cmd", "wifi", "connect-network", "AndroidWifi", "open", check=False)
            time.sleep(3)
    raise RuntimeError("the emulator has no Wi-Fi: " + adb("shell", "cmd wifi status", check=False)[:400])


def over_wifi():
    """The application's connections to the car leave through the Wi-Fi: their own address is the one of wlan0."""
    wifi = re.findall(r"inet (10[0-9.]+)/", adb("shell", "ip", "-4", "addr", "show", "wlan0"))
    own = []
    for line in (adb("shell", "cat", "/proc/net/tcp", "/proc/net/tcp6")).splitlines():
        f = line.split()
        if len(f) > 3 and f[2].endswith((":15E0", ":15E1")) and f[3] == "01":   # 5600, 5601, established
            h = f[1].split(":")[0][-8:]
            own.append(".".join(str(int(h[i:i + 2], 16)) for i in (6, 4, 2, 0)))
    if not own or any(a not in wifi for a in own):
        print(f"     connections from {own}, Wi-Fi {wifi}", flush=True)
        return False
    return True


def wifi_lost():
    adb("shell", "svc", "wifi", "disable")
    for _ in range(50):
        if "10.0.2." not in adb("shell", "ip", "-4", "addr", "show", "wlan0", check=False):
            return
        time.sleep(0.2)
    raise RuntimeError("the emulator's Wi-Fi cannot be switched off")


def main():
    adb("wait-for-device")
    # As with the car's access point: the Wi-Fi has no internet, so the mobile network is the phone's default one.
    # (An emulator reaches this computer over that one as well, which a phone never does with the car: see over_wifi.)
    adb("root")
    time.sleep(3)
    adb("wait-for-device")
    for port in ("80", "443"):   # the system's check for internet fails on the Wi-Fi only
        adb("shell", "iptables", "-I", "OUTPUT", "-o", "wlan0", "-p", "tcp", "--dport", port, "-j", "REJECT")
    adb("shell", "svc", "wifi", "disable")
    time.sleep(3)
    adb("shell", "settings", "put", "global", "hide_error_dialogs", "1")   # other applications' "isn't responding" on a slow emulator
    wifi_ready()
    adb("uninstall", PACKAGE, check=False)
    adb("install", "-r", apk)
    adb("logcat", "-c", check=False)
    adb("shell", "monkey", "-p", PACKAGE, "-c", "android.intent.category.LAUNCHER", "1")
    find("connect", wait=90)
    picture("01-start")

    # The address of the stand.  「接続時に車の Wi-Fi へつなぐ」 stays on: the emulator's Wi-Fi has the
    # route to it, so it is found and used as the car's network.
    time.sleep(3)   # the first seconds after the start are slow on an emulator
    tap("tab-settings")
    find("手動の最大出力")
    adb("shell", "input", "swipe", "500", "1500", "500", "300", "300")
    time.sleep(1)
    picture("02-settings")
    _, (x1, y1, x2, y2) = find("host")
    adb("shell", "input", "tap", str(x2 - 20), str((y1 + y2) // 2))
    adb("shell", "input", "keyevent", "KEYCODE_MOVE_END")
    for _ in range(20):
        adb("shell", "input", "keyevent", "KEYCODE_DEL")
    adb("shell", "input", "text", address)
    adb("shell", "input", "keyevent", "KEYCODE_BACK")   # the keyboard
    time.sleep(1)
    check("the address is entered", lambda: find("host")[0].get("text") == address, 3)
    tap("tab-drive")

    wifi_ready()
    tap("connect")
    check("connected", lambda: find("connection")[0].get("text") == "接続済み", 20)
    check("the connections go over the Wi-Fi, not over the mobile network", over_wifi, 0)
    print(adb("shell", "dumpsys connectivity | grep -E 'NetworkAgentInfo|Active default' | cut -c1-700", check=False))
    time.sleep(2)
    picture("03-connected")
    tap("mode-manual")
    time.sleep(1)
    _, (x1, y1, x2, y2) = find("pad")
    _, (ex1, ey1, ex2, ey2) = find("estop")
    cx, cy = (x1 + x2) / 2, (y1 + y2) / 2

    touch("DOWN", cx, cy)
    touch("MOVE", cx, y1 + 60)
    # As the pad counts it: the share of the limit (153) beyond the stop zone of 0.12.
    duty = round(153 * (1 - 120 / (y2 - y1) - 0.12) / 0.88) / 255
    check(f"finger near the top of the pad: forward at {duty * 255:.0f}/255", lambda: steady(duty), 10)
    picture("04-forward")
    touch("MOVE", x1 + 30, y2 - 60)
    check(f"finger down left: reverse at {duty * 255:.0f}/255", lambda: steady(-duty), 10)
    touch("UP", x1 + 30, y2 - 60)
    check("finger off: the car stops", lambda: drive() == 0, 1)

    touch("DOWN", cx, y1 + 10)
    check("driving again", lambda: drive() > 0.3)
    touch("CANCEL", cx, y1 + 10)
    check("touch taken away by the system: the car stops", lambda: drive() == 0, 1)

    adb("shell", "input", "swipe", str(int(cx)), str(y1 + 10), str(int(cx)), str(y1 + 20), "1500")
    check("after a press of 1.5 s the car stands", lambda: drive() == 0, 1)
    adb("shell", "input", "tap", str((ex1 + ex2) // 2), str((ey1 + ey2) // 2))
    time.sleep(1)
    picture("05-estop")
    touch("DOWN", cx, y1 + 10)
    time.sleep(1)
    check("e-stop: the pad does not drive", lambda: drive() == 0, 0)
    touch("UP", cx, y1 + 10)
    tap("estop-clear")
    time.sleep(1)

    # Home while the finger drives: the system cancels the touch and stops the application.
    touch("DOWN", cx, y1 + 10)
    check("driving", lambda: drive() > 0.3)
    adb("shell", "input", "keyevent", "KEYCODE_HOME")
    check("home: the car stops", lambda: drive() == 0, 2)
    time.sleep(3)
    adb("shell", "monkey", "-p", PACKAGE, "-c", "android.intent.category.LAUNCHER", "1")
    check("back: connected again", lambda: find("connection")[0].get("text") == "接続済み", 20)
    time.sleep(1)
    touch("DOWN", cx, y1 + 10)
    check("drives on a new press", lambda: drive() > 0.3)
    touch("UP", cx, y1 + 10)

    # A recording, and the system's share sheet with its ZIP file.
    tap("tab-recordings")
    tap("record")
    time.sleep(3)
    picture("10-recording")
    tap("record")
    check("the recording is in the list", lambda: any("フレーム（画像" in (n.get("text") or "") and "停止" not in n.get("text") for n in nodes()), 5)
    picture("11-recordings")
    tap("send")
    check("the share sheet offers the ZIP file", lambda: any(re.search(r"RumiCar_\d{8}-\d{6}\.zip", n.get("text") or "") and n.get("package") != PACKAGE for n in nodes()), 15)
    picture("12-share")
    adb("shell", "input", "keyevent", "KEYCODE_BACK")
    check("connected after the share sheet", lambda: find("connection")[0].get("text") == "接続済み", 20)

    # Another pack from the list, then a driving program picked from the phone's files.
    tap("tab-versions")
    find("車にある版")
    picture("13-versions")
    current = lambda: os.path.basename(os.readlink(os.path.join(work, "state", "current", "pack")))  # noqa: E731
    tap("使う")
    check("「使う」: another pack runs", lambda: current() != "stand-cam-0.1.0", 10)
    sample = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", "car", "packs", "py-sample", "drive.py")
    adb("push", sample, "/sdcard/Download/drive.py")
    tap("push")
    pick_download("drive.py")
    check("a drive.py from the phone's files runs on the car", lambda: current().startswith("drive-2"), 30)
    time.sleep(2)
    picture("14-sent")
    check("connected after the picker", lambda: find("connection")[0].get("text") == "接続済み", 20)
    tap("tab-drive")
    time.sleep(1)

    # The phone loses the car's Wi-Fi while driving (an emulator has the mobile network besides).
    for _ in range(3):
        touch("DOWN", cx, y1 + 10)
        check("driving", lambda: drive() > 0.3)
        wifi_lost()
        check("Wi-Fi lost: the car stops", lambda: drive() == 0, 3)
        touch("UP", cx, y1 + 10)
        check("Wi-Fi lost: noticed at once, not after the timeout", lambda: find("connection")[0].get("text").startswith("再接続"), 4)
        picture("06-wifi-lost")
        wifi_ready()
        check("Wi-Fi back: connected again, without a dialog in the way", lambda: shown("connection") == "接続済み", 30)
        check("over the Wi-Fi", over_wifi, 0)
        time.sleep(1)

    adb("shell", "settings", "put", "system", "accelerometer_rotation", "0")
    adb("shell", "settings", "put", "system", "user_rotation", "1")
    time.sleep(3)
    picture("06-landscape")
    _, (x1, y1, x2, y2) = find("pad")
    touch("DOWN", (x1 + x2) / 2, y1 + 10)
    check("sideways: the pad drives", lambda: drive() > 0.3)
    touch("UP", (x1 + x2) / 2, y1 + 10)
    adb("shell", "settings", "put", "system", "user_rotation", "0")
    time.sleep(3)

    _, tab_drive = find("tab-drive")
    _, tab_status = find("tab-status")
    tap("tab-log")
    time.sleep(1)
    picture("08-log")
    tap_at(tab_status)
    time.sleep(1)
    picture("07-status")
    adb("shell", "input", "keyevent", "KEYCODE_BACK")   # leads to 「走行」; the status page changes all the time, so the screen is read there
    time.sleep(1)
    check("Back: from another tab to the driving page", lambda: shown("pad") is not None, 5)
    adb("shell", "input", "keyevent", "KEYCODE_BACK")
    time.sleep(2)
    check("Back while the car is used: the application stays", lambda: shown("connection") == "接続済み", 5)
    tap_at(tab_drive)
    time.sleep(1)
    tap("connect")
    check("disconnected", lambda: find("connection")[0].get("text") == "切断", 5)
    picture("09-disconnected")
    pid = adb("shell", "pidof", PACKAGE, check=False).strip()
    check("the application is still running", lambda: pid != "", 0)

    # An e-stop outlives the application, which the system may end at any time in the background.
    tap("connect")
    check("connected once more", lambda: shown("connection") == "接続済み", 20)
    wifi_lost()
    check("no connection", lambda: (shown("connection") or "").startswith("再接続"), 8)
    tap("estop")
    check("e-stop without a connection: waits to be sent", lambda: shown("estop") == "停止を送信待ち", 5)
    adb("shell", "input", "keyevent", "KEYCODE_HOME")
    time.sleep(5)
    adb("shell", "am", "kill", PACKAGE)
    time.sleep(2)
    check("ended by the system", lambda: adb("shell", "pidof", PACKAGE, check=False).strip() == "", 5)
    wifi_ready()
    adb("shell", "monkey", "-p", PACKAGE, "-c", "android.intent.category.LAUNCHER", "1")
    find("connect", wait=90)
    check("started again: still waits to be sent", lambda: shown("estop") == "停止を送信待ち", 5)
    tap("connect")
    check("sent with the connection", lambda: shown("estop") == "非常停止中", 20)
    tap("estop-clear")
    check("cleared", lambda: shown("estop") == "非常停止", 5)
    tap("connect")


if __name__ == "__main__":
    try:
        main()
    except Exception as e:  # the pictures and the log tell more than the stack
        print("FAIL", e)
        failures.append(str(e))
        picture("99-failure")
    if failures:
        print(adb("shell", "dumpsys connectivity | grep -E 'NetworkAgentInfo|Active default' | cut -c1-900", check=False))
        print(adb("shell", "ip rule; ip route show table all | grep -v local | head -40; ip addr show wlan0", check=False))
        print(adb("logcat", "-d", "-s", "RumiCar", check=False)[-3000:])
        print(adb("logcat", "-d", "-b", "crash", check=False)[-8000:])
        print(adb("logcat", "-d", "-s", "DOTNET", "AndroidRuntime", "monodroid", "mono-rt", check=False)[-4000:])
    print("all checks passed" if not failures else f"{len(failures)} checks failed")
    sys.exit(1 if failures else 0)
