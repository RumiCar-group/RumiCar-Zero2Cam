import base64, io, os, subprocess, sys, time, traceback
from pywinauto import Application, keyboard
from PIL import ImageGrab
D = "Ubuntu-24.04"
fails = []
os.makedirs("pictures", exist_ok=True)
def wsl(cmd, **k): return subprocess.run(["wsl", "-d", D, "-u", "root", "-e", "bash", "-c", cmd], capture_output=True, text=True, encoding="utf-8", errors="replace", **k).stdout
car = None
def start_car():
    global car
    car = subprocess.Popen(["wsl", "-d", D, "-u", "root", "-e", "bash", "-c", "cd /root/repo && RUMICAR_STAND_IMAGE=/root/repo/car/tests/data/vision/frame.ppm exec /root/stand/core/rumicar-core-stand /root/stand/core.json >> /root/stand.log 2>&1"])
def sig(s): wsl(f"pkill -{s} -f rumicar-core-stand")
def drive():
    for _ in range(20):
        v = wsl("cd /root/stand/pwmchip; for f in pwm0/duty_cycle pwm0/period pwm1/duty_cycle pwm1/period; do cat $f; echo; done").split()
        try:
            a, b, c, d = map(int, v)
            return a / b - c / d
        except (ValueError, ZeroDivisionError): pass
    return float("nan")
def picture(n):
    im = ImageGrab.grab(); im.save(f"pictures/{n}.png"); im.thumbnail((1100, 800)); b = io.BytesIO(); im.convert("RGB").save(b, "JPEG", quality=55)
    print(f"PICTURE {n} {base64.b64encode(b.getvalue()).decode()}", flush=True)
def check(what, cond, wait=5.0):
    t = time.time()
    while True:
        try: ok = cond()
        except Exception as e: ok = False; err = e
        if ok: print(f"OK   {what} ({time.time()-t:.2f} s)", flush=True); return True
        if time.time() - t > wait:
            print(f"FAIL {what}  [{estop()!r} {state()} drive {drive()}]", flush=True); fails.append(what); picture(f"fail-{len(fails)}"); return False
        time.sleep(0.05)
def holds(what, cond, secs):
    t = time.time()
    while time.time() - t < secs:
        if not cond():
            print(f"FAIL {what} after {time.time()-t:.1f} s [{estop()!r} {state()} drive {drive()}]", flush=True); fails.append(what); picture(f"fail-{len(fails)}"); return
        time.sleep(0.1)
    print("OK   " + what, flush=True)
def launch():
    global app, win
    app = Application(backend="uia").start(os.path.abspath("out/RumiCarDriveManager.exe"))
    win = app.window(title_re=".*RumiCar.*")
    win.wait("visible", 60)
def button(name): return win.child_window(title=name, control_type="Button").wrapper_object()
def texts(): return [t.window_text() for t in win.descendants(control_type="Text")]
def found(get):
    for _ in range(8):
        v = get()
        if v != "?": return v
        time.sleep(.05)
    return "?"
def estop(): return found(lambda: next((t for t in texts() if t.startswith("非常停止: ")), "?"))
def state(): return found(lambda: next((t for t in texts() if t in ("切断", "接続", "接続中…", "再接続待ち…") or t.startswith("再接続中")), "?"))
def enabled(n): return button(n).is_enabled()
def standing(): return abs(drive()) < 0.02
def key(k, down): keyboard.send_keys("{%s %s}" % (k, "down" if down else "up"))
try:
    start_car(); time.sleep(4); print(wsl("tail -3 /root/stand.log")); print("duty", drive())
    launch(); picture("01-start")
    check("before: 非常停止 and 解除 cannot be pressed", lambda: not enabled("非常停止") and not enabled("非常停止解除"))
    host = next(e for e in win.descendants(control_type="Edit") if "10.42" in (e.get_value() or "")); host.set_edit_text("127.0.0.1")
    button("接続").invoke()
    check("connected", lambda: state() == "接続" and enabled("非常停止") and enabled("非常停止解除"), 15); picture("02-connected")
    button("手動").invoke(); time.sleep(1); win.set_focus()
    key("UP", True); check("↑: drives", lambda: drive() > 0.3); key("UP", False); check("released: stops", standing, 1.5)
    print("--- e-stop during an interruption")
    key("UP", True); check("drives", lambda: drive() > 0.3)
    sig("STOP"); time.sleep(1.2); button("非常停止").invoke(); key("UP", False); time.sleep(1.0); sig("CONT")
    check("stopped", lambda: "作動中" in estop() and standing(), 12); holds("stays stopped", lambda: "作動中" in estop() and standing(), 4)
    button("自動").invoke(); holds("auto does not drive", lambda: "作動中" in estop() and standing(), 3); picture("03-estop")
    button("手動").invoke(); time.sleep(.5); button("非常停止解除").invoke(); check("cleared", lambda: estop().endswith("なし"))
    print("--- the car is gone")
    sig("KILL"); check("reconnecting", lambda: state().startswith("再接続"), 8)
    check("非常停止 can be pressed", lambda: enabled("非常停止") and not enabled("非常停止解除"))
    button("非常停止").invoke(); check("送信待ち, 解除 enabled", lambda: "送信待ち" in estop() and enabled("非常停止解除")); picture("04-waiting")
    button("非常停止解除").invoke(); check("taken back", lambda: estop().endswith("なし") and not enabled("非常停止解除"))
    button("非常停止").invoke(); time.sleep(.5); start_car()
    check("sent with the connection", lambda: state() == "接続" and "作動中" in estop() and standing(), 20); holds("stays", lambda: "作動中" in estop(), 3)
    button("非常停止解除").invoke(); check("cleared", lambda: estop().endswith("なし"))
    print("--- cancel, connect again, disconnect")
    sig("KILL"); check("reconnecting", lambda: state().startswith("再接続"), 8)
    button("再接続を中止").invoke(); check("idle, buttons off", lambda: state() == "切断" and not enabled("非常停止") and not enabled("非常停止解除"), 8)
    start_car(); time.sleep(3); button("接続").invoke(); check("connected", lambda: state() == "接続", 15)
    button("切断").invoke(); check("disconnected", lambda: state() == "切断" and not enabled("非常停止"), 8)
    button("接続").invoke(); check("connected", lambda: state() == "接続" and enabled("非常停止"), 15)
    print("--- closing the window")
    p = app.process; alive = lambda: str(p) in subprocess.run(["tasklist", "/FI", f"PID eq {p}"], capture_output=True, text=True, errors="replace").stdout
    sig("KILL"); check("waiting to reconnect", lambda: state() == "再接続待ち…", 8)
    win.close(); t = time.time()
    while alive() and time.time() - t < 10: time.sleep(.1)
    print(("OK  " if not alive() else "FAIL"), f"closed while waiting to reconnect ({time.time()-t:.1f} s)", flush=True)
    if alive(): fails.append("close"); picture("fail-close"); app.kill()
    start_car(); time.sleep(3); launch(); host = next(e for e in win.descendants(control_type="Edit") if e.is_enabled() and "." in (e.get_value() or "")); host.set_edit_text("127.0.0.1"); button("接続").invoke(); check("connected", lambda: state() == "接続", 15)
    p = app.process; win.close(); t = time.time()
    while alive() and time.time() - t < 10: time.sleep(.1)
    print(("OK  " if not alive() else "FAIL"), f"closed while connected ({time.time()-t:.1f} s)", flush=True)
    if alive(): fails.append("close2")
except Exception:
    traceback.print_exc(); fails.append("exception"); picture("fail-exception")
print(wsl("tail -15 /root/stand.log")); sig("TERM")
print("all checks passed" if not fails else f"{len(fails)} failed"); sys.exit(1 if fails else 0)
