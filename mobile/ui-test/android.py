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


def answer(seen):
    """Android's own question about a Wi-Fi without internet, as with the car's: "Yes", as the README tells the user."""
    if any("no internet access. Stay connected?" in (n.get("text") or "") for n in seen):
        for n in seen:
            if n.get("resource-id") == "android:id/button1":
                print("     Android asks whether to stay on the Wi-Fi without internet: Yes", flush=True)
                tap_at(tuple(map(int, re.findall(r"\d+", n.get("bounds")))))
                time.sleep(1)
                return True
    return False


def find(name, wait=20):
    """The centre and bounds of an element by AutomationId or text."""
    until = time.time() + wait
    while True:
        seen = nodes()
        for n in seen:   # "... isn't responding" about another application, on a slow emulator: "Wait"
            if n.get("resource-id") == "android:id/aerr_wait" and "RumiCar" not in str([m.get("text") for m in seen]):
                tap_at(tuple(map(int, re.findall(r"\d+", n.get("bounds")))))
        if answer(seen):
            continue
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
    seen = nodes()
    if answer(seen):
        seen = nodes()
    return next((n.get("text") for n in seen if n.get("resource-id", "").split("/")[-1] == name), None)


def press_connect():
    """「接続」.  Android's question about the Wi-Fi may come up at any moment and take the touch: answered, and pressed again."""
    for _ in range(4):
        time.sleep(2)
        if shown("connection") != "切断":
            return
        tap("connect")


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
            picture(f"98-failure-{len(failures)}")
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
    # Android runs ahead of a moving finger (by up to half of the last step) and keeps that position while the finger's own
    # does not change at all.  A real finger is never that still: it trembles by a pixel or two, as here.
    for dy in (0, 2, 1, 0) if action == "MOVE" else (0,):
        adb("shell", "input", "motionevent", action, str(int(x)), str(int(y) + dy))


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


def dp(value):
    return value * int(re.findall(r"\d+", adb("shell", "wm", "density"))[-1]) / 160


def screen_height():
    return int(re.findall(r"(\d+)x(\d+)", adb("shell", "wm", "size"))[-1][1])


def in_reach(name, width, height):
    """The element is whole on a screen of this size, and large enough for a finger."""
    _, (x1, y1, x2, y2) = find(name)
    ok = x1 >= 0 and y1 >= 0 and x2 <= width and y2 <= height and min(x2 - x1, y2 - y1) >= dp(48) - 2
    if not ok:
        print(f"     {name}: {(x1, y1, x2, y2)} of {width}x{height}", flush=True)
    return ok


def small_screen_large_text():
    """A phone of 360 x 640 dp with the largest text and the dark theme, upright and sideways; connected, the pad in manual mode."""
    try:
        adb("shell", "cmd", "uimode", "night", "yes")
        adb("shell", "wm", "size", "1080x1920")
        adb("shell", "wm", "density", "480")
        adb("shell", "settings", "put", "system", "font_scale", "2.0")   # Android makes the page anew for it
        time.sleep(5)
        # Started anew, as on a phone of that size (MAUI keeps the density that it was started with).
        adb("shell", "am", "force-stop", PACKAGE)
        adb("shell", "monkey", "-p", PACKAGE, "-c", "android.intent.category.LAUNCHER", "1")
        find("connect", wait=90)
        press_connect()
        check("large text: connected", lambda: find("connection")[0].get("text") == "接続済み", 30)
        for rotation, width, height in (("0", 1080, 1920), ("1", 1920, 1080)):
            adb("shell", "settings", "put", "system", "user_rotation", rotation)
            time.sleep(3)
            # Not 「状態」: it changes all the time, and the screen cannot be read.
            for tab in ("tab-recordings", "tab-versions", "tab-settings", "tab-log", "tab-drive"):
                tap(tab)
                time.sleep(1)
                picture(f"20-small-{rotation}-{tab}")
                for name in ("estop", "estop-clear", "connect"):
                    check(f"small screen, rotation {rotation}, {tab}: {name} in reach", lambda: in_reach(name, width, height), 3)
            tap("mode-manual")
            time.sleep(1)
            _, (x1, y1, x2, y2) = find("pad")
            check(f"small screen, rotation {rotation}: the pad is at least 70 dp high", lambda: y2 - y1 >= dp(70), 0)
            touch("DOWN", (x1 + x2) / 2, y1 + 10)
            check(f"small screen, rotation {rotation}: the pad drives", lambda: drive() > 0.3)
            touch("UP", (x1 + x2) / 2, y1 + 10)
            check("finger off: the car stops", lambda: drive() == 0, 1)
    finally:
        adb("shell", "settings", "put", "system", "user_rotation", "0")
        adb("shell", "settings", "put", "system", "font_scale", "1.0")
        adb("shell", "wm", "density", "reset")
        adb("shell", "wm", "size", "reset")
        adb("shell", "cmd", "uimode", "night", "no")
        time.sleep(5)
    check("the usual screen again: connected", lambda: find("connection")[0].get("text") == "接続済み", 30)


def main():
    adb("wait-for-device")
    # As with the car's access point: the Wi-Fi has no internet, so the mobile network is the phone's default one.
    # (An emulator reaches this computer over that one as well, which a phone never does with the car: see over_wifi.)
    for _ in range(5):   # right after the start the connection may still be closed once
        if "cannot run as root" in adb("root", check=False) or adb("shell", "id", "-u", check=False).strip() == "0":
            break
        time.sleep(3)
        adb("wait-for-device")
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
    switches = [n for n in nodes() if n.get("class", "").endswith("Switch")]
    check("the switches have names for TalkBack", lambda: switches and all(n.get("content-desc") for n in switches), 0)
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
    check("the screen stays on while connected", lambda: "WindowManager" in adb("shell", "dumpsys power | grep SCREEN_BRIGHT_WAKE_LOCK", check=False))
    _, before = find("pad")
    tap("mode-manual")
    time.sleep(1)
    _, (x1, y1, x2, y2) = find("pad")
    check("the pad stays in its place when the text above it changes", lambda: (x1, y1, x2, y2) == before, 0)
    check("after the keyboard: the pad ends above the strip of the home gesture (24 dp)", lambda: y2 <= screen_height() - dp(24), 0)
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
    touch("UP", cx, y1 + 10)   # the finger leaves the glass after all: Android 16 takes no other touch before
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

    small_screen_large_text()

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
    press_connect()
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
    press_connect()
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
