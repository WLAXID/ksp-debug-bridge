# -*- coding: utf-8 -*-
"""MCP server for the KSP debug bridge: exposes bridge commands to an agent as tools.
stdio transport (JSON-RPC 2.0, one message per line), no third-party libraries.
  python -I kspmcp.py
The bridge is the GameData/zz_DebugBridge plugin (plugin/DebugBridge.cs), listening on 127.0.0.1:48653.
Environment: KSP_GAME_DIR (game folder), KSP_BRIDGE_PORT, KSP_WINDOW (e.g. 1920x1080).

Safety: the server only forwards commands to a local port. Starting and quitting the game are separate
tools, so an agent cannot do either by accident inside a generic command.
"""
import base64
import json
import os
import socket
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))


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
PROTO = "2025-06-18"

sys.stdin.reconfigure(encoding="utf-8")
sys.stdout.reconfigure(encoding="utf-8", newline="\n")


def bridge(args, timeout=130):
    with socket.create_connection(("127.0.0.1", PORT), timeout=5) as s:
        s.settimeout(timeout)
        s.sendall(("\t".join(str(a) for a in args) + "\n").encode("utf-8"))
        buf = b""
        while not buf.endswith(b"\n"):
            chunk = s.recv(1 << 16)
            if not chunk:
                break
            buf += chunk
    return json.loads(buf.decode("utf-8"))


def running():
    out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq KSP_x64.exe"], capture_output=True, text=True, errors="replace").stdout
    return "KSP_x64.exe" in out


def text(obj):
    return {"content": [{"type": "text", "text": obj if isinstance(obj, str) else json.dumps(obj, ensure_ascii=False)}]}


COMMANDS_HELP = (
    "Команды моста (аргументы через список args): ping, status, newgame <сохранение>, loadsave <сохранение>, "
    "scene <MAINMENU|SPACECENTER|EDITOR|FLIGHT|TRACKSTATION>, launch <файл.craft> [LaunchPad], telemetry, parts, "
    "stage, throttle <0..1>, ctl <ось> <значение>, group <имя> [on|off], sasmode <режим>, warp <индекс> [физ], "
    "physwarp <индекс>, revert, orbit <км>, spin <скорость>, eva, switch <имя>, camera <поле> <значение>… "
    "(dist, pitch, hdg, fov, mode, map, ui, part <часть имени>|root), cameras, camset, deploy [off], nodes [подстрока], "
    "check [допуск_м] (все ли детали соединены, зазоры между узлами — в ангаре или в полёте), "
    "editor load|save <файл> / editor parts / editor cam <поле> <значение>, obj <Тип> [поле [значение]], "
    "mj dump|get|set|enable|call|modules …, get/set <Тип.статическое_поле> [значение], find <Тип>, look [N] [x0 y0 x1 y1] [мин_пикс] (что видит камера: путь, сетка, шейдер, DLL-владелец; прямоугольник в пикселях экрана), perf (время кадров с прошлого вызова), prof start|report|reset|stop (профилировщик по модам и камерам), log <текст>, "
    "dumptex, rec. Снимок кадра — отдельный инструмент ksp_shot, выход из игры — ksp_quit."
)

TOOLS = [
    {"name": "ksp_status", "description": "Состояние игры: запущена ли, сцена, готовность, FPS, активный аппарат.",
     "inputSchema": {"type": "object", "properties": {}}},
    {"name": "ksp_command", "description": "Выполнить команду отладочного моста в запущенной игре. " + COMMANDS_HELP,
     "inputSchema": {"type": "object", "properties": {
         "command": {"type": "string", "description": "Имя команды, например telemetry"},
         "args": {"type": "array", "items": {"type": "string"}, "description": "Аргументы команды"},
         "timeout": {"type": "number", "description": "Ожидание ответа, с (по умолчанию 130)"}},
         "required": ["command"]}},
    {"name": "ksp_shot", "description": "Снимок окна игры (только игра, не экран). Возвращает картинку PNG.",
     "inputSchema": {"type": "object", "properties": {
         "path": {"type": "string", "description": "Куда сохранить PNG (по умолчанию во временную папку)"}}}},
    {"name": "ksp_wait", "description": "Ждать сцену (scene=MAINMENU/SPACECENTER/EDITOR/FLIGHT) или готовность полёта (flight=true).",
     "inputSchema": {"type": "object", "properties": {
         "scene": {"type": "string"}, "flight": {"type": "boolean"},
         "seconds": {"type": "number", "description": "Предел ожидания, с (по умолчанию 600)"}}}},
    {"name": "ksp_log", "description": "Последние строки KSP.log с фильтром (журнал пишется с задержкой).",
     "inputSchema": {"type": "object", "properties": {
         "lines": {"type": "integer", "description": "Сколько строк (по умолчанию 60)"},
         "filter": {"type": "string", "description": "Подстрока, например EXC или [LR91]"}}}},
    {"name": "ksp_craft_check", "description": "Проверить файл .craft без игры: у каждой детали есть родитель, все детали достижимы от корня, ссылки узлов целы. Точные зазоры — команда моста check в ангаре.",
     "inputSchema": {"type": "object", "properties": {"path": {"type": "string"}}, "required": ["path"]}},
    {"name": "ksp_run", "description": (
        "Выполнить в игре последовательность шагов за один вызов, без ходов модели между ними (реакция ~0,1–0,3 с). "
        "Шаг — объект одного из видов: {\"cmd\": \"stage\"} или {\"cmd\": \"throttle\", \"args\": [\"1\"]} (любая команда моста); "
        "{\"sleep\": 2}; {\"until\": \"alt > 10000 and vSpeed > 0\", \"timeout\": 120}; {\"log\": \"текст\"}. "
        "Условия — выражения по полям телеметрии: alt, radarAlt, vSpeed, hSpeed, srfSpeed, obtSpeed, mach, q, g, mass, throttle, stage, "
        "pitch, heading, thrust, engines, enginesOn, ap, pe, inc, ecc, met, ut, situation (строка), landed, splashed, parts; "
        "res('ElectricCharge') — количество ресурса, resfrac('NTO') — доля от полного; операции and/or/not, сравнения, + - * /, abs/min/max. "
        "abort_if — общее условие аварийной остановки (тогда тяга 0). Возвращает журнал шагов с временем и итоговую телеметрию."),
     "inputSchema": {"type": "object", "properties": {
         "steps": {"type": "array", "items": {"type": "object"}},
         "abort_if": {"type": "string", "description": "Например: \"pitch < 30 and alt < 20000\""},
         "poll": {"type": "number", "description": "Период опроса телеметрии в until, с (по умолчанию 0.1)"}},
         "required": ["steps"]}},
    {"name": "ksp_ascent", "description": (
        "Вывести активный аппарат со стартового стола на круговую орбиту автопилотом MechJeb (PVG) за один вызов: "
        "задаёт орбиту и горячее разделение, включает автопилот, даёт зажигание, отпускает зажимы, ждёт орбиты, падения или предела времени. "
        "Возвращает краткий журнал (строка раз в 10 с, смены ступеней) и итог. Долгий: 5–10 минут."),
     "inputSchema": {"type": "object", "properties": {
         "orbit_km": {"type": "number", "description": "Высота круговой орбиты, км (по умолчанию 200)"},
         "inclination": {"type": "number", "description": "Наклонение, градусы (по умолчанию широта старта)"},
         "hot_staging_lead": {"type": "number", "description": "Опережение горячего разделения, с (по умолчанию 2.5)"},
         "timeout": {"type": "number", "description": "Предел, с (по умолчанию 900)"},
         "mj": {"type": "object", "description": "Доп. настройки MechJeb: {\"MechJebModuleAscentSettings.MaxAoA\": \"3\"}"}}}},
    {"name": "ksp_start", "description": "Запустить игру в окне (только если она не запущена). Делать только по просьбе пользователя.",
     "inputSchema": {"type": "object", "properties": {}}},
    {"name": "ksp_quit", "description": "Закрыть игру через мост. Только копию, запущенную агентом, и только по договорённости с пользователем.",
     "inputSchema": {"type": "object", "properties": {"confirm": {"type": "boolean", "description": "Должно быть true"}}, "required": ["confirm"]}},
]



import ast

_ALLOWED = (ast.Expression, ast.BoolOp, ast.And, ast.Or, ast.UnaryOp, ast.Not, ast.USub, ast.UAdd, ast.BinOp, ast.Add, ast.Sub,
            ast.Mult, ast.Div, ast.Mod, ast.Compare, ast.Eq, ast.NotEq, ast.Lt, ast.LtE, ast.Gt, ast.GtE, ast.Name, ast.Load,
            ast.Constant, ast.Call, ast.In, ast.NotIn, ast.Tuple, ast.List)
_FUNCS = {"abs", "min", "max", "res", "resfrac"}


def compile_cond(expr):
    tree = ast.parse(expr, mode="eval")
    for n in ast.walk(tree):
        if not isinstance(n, _ALLOWED):
            raise ValueError("недопустимо в условии: " + type(n).__name__)
        if isinstance(n, ast.Call) and not (isinstance(n.func, ast.Name) and n.func.id in _FUNCS):
            raise ValueError("в условии можно вызывать только abs/min/max/res/resfrac")
    return compile(tree, "<cond>", "eval")


def eval_cond(code, tel):
    r = tel.get("resources") or {}
    env = {k: v for k, v in tel.items() if k != "resources"}
    env.update(abs=abs, min=min, max=max,
               res=lambda n: (r.get(n) or [0, 0])[0],
               resfrac=lambda n: (r.get(n) or [0, 0])[0] / ((r.get(n) or [0, 1])[1] or 1))
    return bool(eval(code, {"__builtins__": {}}, env))


def telemetry():
    t = bridge(["telemetry"], timeout=10)
    if not t.get("ok"):
        raise RuntimeError("нет телеметрии: " + str(t.get("error")))
    return t


def brief(t):
    keys = ("met", "situation", "alt", "vSpeed", "srfSpeed", "obtSpeed", "q", "stage", "thrust", "throttle", "pitch", "heading", "ap", "pe", "inc", "mass")
    out = {k: (round(t[k], 2) if isinstance(t.get(k), float) else t.get(k)) for k in keys if k in t}
    out["resources"] = {k: round(v[0], 1) for k, v in (t.get("resources") or {}).items() if not k.startswith("_")}
    return out


def run_steps(steps, abort_if=None, poll=0.1):
    t0, log = time.time(), []
    ab = compile_cond(abort_if) if abort_if else None
    stamp = lambda: round(time.time() - t0, 2)
    for i, s in enumerate(steps):
        if "cmd" in s:
            r = bridge([s["cmd"]] + [str(x) for x in s.get("args", [])], timeout=float(s.get("timeout", 30)))
            log.append([stamp(), i, s["cmd"], r])
            if not r.get("ok"):
                return log, "шаг %d не выполнен" % i
        elif "sleep" in s:
            end = time.time() + float(s["sleep"])
            while time.time() < end:
                if ab is not None:
                    tel = telemetry()
                    if eval_cond(ab, tel):
                        bridge(["throttle", "0"]); log.append([stamp(), i, "ABORT", abort_if]); return log, "аварийная остановка"
                time.sleep(min(poll, max(0, end - time.time())))
            log.append([stamp(), i, "sleep", s["sleep"]])
        elif "until" in s:
            code, end = compile_cond(s["until"]), time.time() + float(s.get("timeout", 300))
            while True:
                tel = telemetry()
                if ab is not None and eval_cond(ab, tel):
                    bridge(["throttle", "0"]); log.append([stamp(), i, "ABORT", abort_if, brief(tel)]); return log, "аварийная остановка"
                if eval_cond(code, tel):
                    log.append([stamp(), i, "until", s["until"], {k: brief(tel)[k] for k in ("met", "alt", "vSpeed", "ap", "stage") if k in tel}])
                    break
                if time.time() > end:
                    log.append([stamp(), i, "TIMEOUT", s["until"], brief(tel)]); return log, "не дождался шага %d" % i
                time.sleep(poll)
        elif "log" in s:
            log.append([stamp(), i, "log", s["log"]])
        else:
            raise ValueError("непонятный шаг %d: %s" % (i, s))
    return log, "готово"


def ascent(a):
    orbit = float(a.get("orbit_km", 200)) * 1000
    t = telemetry()
    inc = float(a.get("inclination", abs(t.get("lat", 28.6))))
    sets = {
        "MechJebModuleAscentSettings.AscentTypeInteger": "1",
        "MechJebModuleAscentSettings.DesiredOrbitAltitude": str(orbit),
        "MechJebModuleAscentSettings.DesiredApoapsis": str(orbit),
        "MechJebModuleAscentSettings.DesiredInclination": str(inc),
        "MechJebModuleAscentSettings._autostage": "True",
        "MechJebModuleStagingController.HotStaging": "True",
        "MechJebModuleStagingController.HotStagingLeadTime": str(a.get("hot_staging_lead", 2.5)),
    }
    sets.update({k: str(v) for k, v in (a.get("mj") or {}).items()})
    log = []
    for k, v in sets.items():
        log.append("set %s = %s" % (k, bridge(["mj", "set", k, v]).get("value")))
    log.append("автопилот: " + str(bridge(["mj", "enable", "MechJebModuleAscentPVGAutopilot", "on"]).get("value")))
    bridge(["throttle", "1"])
    time.sleep(0.5)
    bridge(["stage"])
    fails = 0
    t0, last_line, last_stage, lifted, end = time.time(), -99, None, False, time.time() + float(a.get("timeout", 900))
    result = "предел времени"
    while time.time() < end:
        try:
            t = telemetry()
        except Exception as e:
            fails += 1
            log.append("%5.0f нет телеметрии: %s" % (time.time() - t0, e))
            if fails >= 5 and not running():
                return {"result": "игра закрылась", "seconds": round(time.time() - t0), "log": log}
            time.sleep(1); continue
        fails = 0
        el = time.time() - t0
        if t["situation"] == "FLYING":
            lifted = True
        if not lifted and el > 12 and t["thrust"] > 100 and t["situation"] == "PRELAUNCH":
            bridge(["stage"]); log.append("%5.0f отпускаю зажимы" % el); lifted = True
        stage_changed = last_stage is not None and t["stage"] != last_stage
        if el - last_line >= 10 or stage_changed:
            st = bridge(["mj", "get", "MechJebModuleAscentPVGAutopilot.Status"]).get("value", "?")
            log.append("%5.0f %s выс %.1f км, пов %.0f м/с, орб %.0f, ап %.0f км, пе %.0f км, ступ %d, тяга %.0f кН, масса %.1f т | %s" % (
                el, t["situation"], t["alt"] / 1000, t["srfSpeed"], t["obtSpeed"], t["ap"] / 1000, t["pe"] / 1000, t["stage"], t["thrust"], t["mass"], st))
            last_line = el
        last_stage = t["stage"]
        if lifted and t["situation"] in ("LANDED", "SPLASHED"):
            result = "упал"; break
        if t["situation"] == "ORBITING" and t["pe"] > 0.9 * orbit and t["thrust"] < 1:
            result = "на орбите"; break
        if lifted and el > 30 and str(bridge(["mj", "get", "MechJebModuleAscentPVGAutopilot.Enabled"]).get("value")) == "False":
            result = "автопилот выключился"; break
        time.sleep(1)
    return {"result": result, "seconds": round(time.time() - t0), "log": log, "final": brief(telemetry())}

def call_tool(name, a):
    if name == "ksp_status":
        if not running():
            return text({"running": False})
        try:
            st = bridge(["status"], timeout=10)
        except OSError as e:
            return text({"running": True, "bridge": "нет связи (игра ещё грузится?)", "error": str(e)})
        st["running"] = True
        return text(st)
    if name == "ksp_command":
        cmd = a["command"].strip()
        if cmd.lower() in ("quit",):
            raise ValueError("для выхода из игры есть отдельный инструмент ksp_quit")
        return text(bridge([cmd] + [str(x) for x in a.get("args", [])], timeout=float(a.get("timeout", 130))))
    if name == "ksp_run":
        log, res = run_steps(a["steps"], a.get("abort_if"), float(a.get("poll", 0.1)))
        try:
            fin = brief(telemetry())
        except Exception as e:
            fin = str(e)
        return text({"result": res, "log": log, "final": fin})
    if name == "ksp_ascent":
        return text(ascent(a))
    if name == "ksp_shot":
        path = a.get("path") or os.path.join(os.environ.get("TEMP", HERE), "ksp_shot_%d.png" % int(time.time()))
        r = bridge(["shot", path, "png"], timeout=60)
        if not r.get("ok"):
            return text(r)
        for _ in range(50):
            if os.path.exists(path) and os.path.getsize(path) > 0:
                break
            time.sleep(0.1)
        data = base64.b64encode(open(path, "rb").read()).decode("ascii")
        return {"content": [{"type": "image", "data": data, "mimeType": "image/png"},
                            {"type": "text", "text": "сохранено: " + path}]}
    if name == "ksp_wait":
        t_end = time.time() + float(a.get("seconds", 600))
        last = None
        while time.time() < t_end:
            try:
                last = bridge(["status"], timeout=10)
                if a.get("flight") and last.get("scene") == "FLIGHT" and last.get("flightReady") and last.get("unpacked"):
                    return text(last)
                if a.get("scene") and last.get("scene") == a["scene"].upper() and last.get("ready"):
                    return text(last)
            except OSError:
                if not running():
                    return text({"ok": False, "error": "игра не запущена"})
            time.sleep(2)
        return text({"ok": False, "error": "не дождался", "last": last})
    if name == "ksp_log":
        n, flt = int(a.get("lines", 60)), a.get("filter")
        with open(os.path.join(GAME, "KSP.log"), encoding="utf-8", errors="replace") as f:
            rows = f.readlines()
        if flt:
            rows = [r for r in rows if flt in r]
        return text("".join(rows[-n:]))
    if name == "ksp_craft_check":
        p = subprocess.run([sys.executable, "-I", os.path.join(HERE, "craftcheck.py"), a["path"]],
                           capture_output=True, text=True, encoding="utf-8", errors="replace")
        return text(p.stdout + p.stderr)
    if name == "ksp_start":
        if running():
            return text({"ok": False, "error": "игра уже запущена"})
        args = [os.path.join(GAME, "KSP_x64.exe"), "-popupwindow", "-screen-fullscreen", "0", "-screen-width", WINDOW[0], "-screen-height", WINDOW[1]]
        p = subprocess.Popen(args, cwd=GAME, creationflags=0x00000008 | 0x00000200,
                             stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        return text({"ok": True, "pid": p.pid})
    if name == "ksp_quit":
        if a.get("confirm") is not True:
            raise ValueError("нужно confirm=true")
        return text(bridge(["quit"], timeout=10))
    raise ValueError("нет такого инструмента: " + name)


def send(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def main():
    for line in sys.stdin:
        line = line.strip()
        if not line:
            continue
        try:
            msg = json.loads(line)
        except ValueError:
            send({"jsonrpc": "2.0", "id": None, "error": {"code": -32700, "message": "parse error"}})
            continue
        mid, method = msg.get("id"), msg.get("method")
        if mid is None:   # notification: no response needed
            continue
        try:
            if method == "initialize":
                ver = (msg.get("params") or {}).get("protocolVersion") or PROTO
                res = {"protocolVersion": ver, "capabilities": {"tools": {}},
                       "serverInfo": {"name": "ksp-debug-bridge", "version": "1.0"}}
            elif method == "ping":
                res = {}
            elif method == "tools/list":
                res = {"tools": TOOLS}
            elif method == "tools/call":
                p = msg.get("params") or {}
                try:
                    res = call_tool(p.get("name"), p.get("arguments") or {})
                except OSError as e:
                    res = dict(text("нет связи с игрой (порт %d): %s" % (PORT, e)), isError=True)
                except Exception as e:   # a tool error is returned as a result, not as a protocol failure
                    res = dict(text("%s: %s" % (type(e).__name__, e)), isError=True)
            else:
                send({"jsonrpc": "2.0", "id": mid, "error": {"code": -32601, "message": "нет метода " + str(method)}})
                continue
            send({"jsonrpc": "2.0", "id": mid, "result": res})
        except Exception as e:
            send({"jsonrpc": "2.0", "id": mid, "error": {"code": -32603, "message": str(e)}})


if __name__ == "__main__":
    main()
