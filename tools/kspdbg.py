# KSP debug bridge client (plugin plugin/DebugBridge.cs, port 127.0.0.1:48653).
# Game folder: KSP_GAME_DIR environment variable (default: the standard Steam library).
#   python -I kspdbg.py start [extra game args]   — start the game in a window (if not running)
#   python -I kspdbg.py wait scene MAINMENU [sec] — wait for a scene;  wait flight [sec] — wait until flight is ready
#   python -I kspdbg.py <command> [args]          — status, newgame, loadsave, launch, telemetry, stage, throttle, ctl,
#       group, sasmode, warp, camera, cameras, shot, dumptex, rec, get, set, find, parts, scene, revert, quit
import json, os, socket, subprocess, sys, time

def find_game():
    """Game folder: KSP_GAME_DIR, otherwise the standard Steam library."""
    d = os.environ.get("KSP_GAME_DIR")
    if d:
        return d
    pf = os.environ.get("ProgramFiles(x86)", r"C:\Program Files (x86)")
    return os.path.join(pf, "Steam", "steamapps", "common", "Kerbal Space Program")


GAME = find_game()
WINDOW = os.environ.get("KSP_WINDOW", "1920x1080").lower().split("x")   # window size at startup
PORT = int(os.environ.get("KSP_BRIDGE_PORT", "48653"))

def call(*args, timeout=130):
    with socket.create_connection(("127.0.0.1", PORT), timeout=5) as s:
        s.settimeout(timeout)
        s.sendall(("\t".join(str(a) for a in args) + "\n").encode("utf-8"))
        buf = b""
        while not buf.endswith(b"\n"):
            chunk = s.recv(1 << 16)
            if not chunk: break
            buf += chunk
    return json.loads(buf.decode("utf-8"))

def running():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq KSP_x64.exe"], capture_output=True, text=True, errors="replace").stdout
    return "KSP_x64.exe" in out

def main():
    sys.stdout.reconfigure(encoding="utf-8")
    a = sys.argv[1:]
    if not a: print(__doc__ or "см. заголовок файла"); return 2
    if a[0] == "start":
        if running(): print(json.dumps({"ok": False, "error": "игра уже запущена"}, ensure_ascii=False)); return 1
        args = [os.path.join(GAME, "KSP_x64.exe"), "-popupwindow", "-screen-fullscreen", "0", "-screen-width", WINDOW[0], "-screen-height", WINDOW[1]] + a[1:]
        p = subprocess.Popen(args, cwd=GAME, creationflags=0x00000008 | 0x00000200, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        print(json.dumps({"ok": True, "pid": p.pid})); return 0
    if a[0] == "wait":
        what = a[1]; t_end = time.time() + float(a[3] if what == "scene" and len(a) > 3 else a[2] if what != "scene" and len(a) > 2 else 600)
        last = None
        while time.time() < t_end:
            try:
                st = call("status"); last = st
                if what == "scene" and st.get("scene") == a[2].upper() and st.get("ready"): break
                if what == "flight" and st.get("scene") == "FLIGHT" and st.get("flightReady") and st.get("unpacked"): break
                if what == "up": break
            except OSError:
                if not running() and what != "up": print(json.dumps({"ok": False, "error": "игра не запущена"}, ensure_ascii=False)); return 1
            time.sleep(2)
        else:
            print(json.dumps({"ok": False, "error": "не дождался", "last": last}, ensure_ascii=False)); return 1
        print(json.dumps(last, ensure_ascii=False)); return 0
    try:
        r = call(*a)
    except OSError as e:
        print(json.dumps({"ok": False, "error": "нет связи с игрой: %s" % e}, ensure_ascii=False)); return 1
    print(json.dumps(r, ensure_ascii=False, indent=1 if len(json.dumps(r)) < 4000 else None))
    return 0 if r.get("ok") else 1

sys.exit(main())
