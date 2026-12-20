# KSP Debug Bridge

A small Kerbal Space Program 1.12 plugin that lets an external script — or an AI agent through MCP — drive the game: load saves, launch craft, fly them, read telemetry, move the camera and grab screenshots of the game window.

*Плагин для KSP 1.12, через который внешний скрипт или ИИ-агент (по MCP) управляет игрой: грузит сохранения, запускает аппараты, летает, читает телеметрию и снимает кадры. Сообщения и описания инструментов — на русском.*

## What's inside

| Path | What it is |
|---|---|
| `plugin/DebugBridge.cs` | The plugin. Listens on `127.0.0.1:48653` only; one request per line (command and args separated by tabs), one JSON line back. |
| `plugin/build.ps1` | Builds `DebugBridge.dll` with Roslyn `csc.exe` against your KSP install, optionally installs it. |
| `tools/kspdbg.py` | Command-line client: `python -I tools/kspdbg.py telemetry`. |
| `tools/kspmcp.py` | MCP server (stdio, no third-party dependencies). |
| `tools/craftcheck.py` | Offline `.craft` checker: every part has a parent, everything is reachable from the root, node links are intact. |
| `agents/ksp-pilot.md` | Optional Claude Code subagent that flies through the MCP tools. |

Requirements: Windows, KSP 1.12.x (x64), Python 3.8+, Visual Studio or Build Tools (for `csc.exe`). MechJeb 2 is needed only for `ksp_ascent` and the `mj` command. Harmony (`GameData/000_Harmony`) is needed to build the plugin.

## Install

```powershell
powershell -ExecutionPolicy Bypass -File plugin\build.ps1 -KspDir "D:\Games\Kerbal Space Program" -Install
```

This puts the DLL into `GameData\zz_DebugBridge\Plugins`. Close the game before installing.

The Python tools find the game through `KSP_GAME_DIR` (default: the standard Steam library). Other settings: `KSP_BRIDGE_PORT` (default `48653`; the plugin port is a constant in the source), `KSP_WINDOW` (window size for `start`, default `1920x1080`).

## MCP

Add to your client's MCP config (for Claude Code — `.mcp.json` in the project; see `.mcp.json.example`):

```json
{
  "mcpServers": {
    "ksp-debug-bridge": {
      "command": "python",
      "args": ["-I", "C:\\path\\to\\ksp-debug-bridge\\tools\\kspmcp.py"],
      "env": { "KSP_GAME_DIR": "D:\\Games\\Kerbal Space Program" }
    }
  }
}
```

Tools: `ksp_status`, `ksp_command` (any bridge command), `ksp_run` (a sequence of commands, sleeps and `until` conditions on telemetry, executed server-side with ~0.1 s reaction), `ksp_ascent` (MechJeb PVG to a circular orbit), `ksp_shot` (PNG of the game window), `ksp_wait`, `ksp_log`, `ksp_craft_check`, `ksp_start`, `ksp_quit` (requires `confirm: true`).

## Bridge commands

`ping`, `status`, `newgame <save> [force]`, `loadsave <save>`, `scene <name>`, `launch <file.craft> [LaunchPad|Runway]`, `telemetry`, `parts`, `stage`, `throttle <0..1>`, `ctl <axis> <value>`, `group <name> [on|off]`, `sasmode <mode>`, `warp`, `physwarp`, `revert`, `orbit <km>`, `spin`, `eva`, `switch`, `camera …`, `cameras`, `camset`, `deploy [off]`, `nodes`, `check [tolerance_m]`, `editor load|save|parts|cam`, `obj`, `mj …`, `get`/`set <Type.staticField>`, `find`, `look [N] [x0 y0 x1 y1] [min_px]` (what the cameras render: hierarchy path, mesh, shader, texture, owning mod DLL, distance, screen rect), `perf` (frame times, percentiles, GC and memory since the previous call), `prof start [mods]|report [N]|reset|stop` (per-mod profiler: self time of every Update/FixedUpdate/LateUpdate/OnGUI and mod coroutine, frame phases and per-camera render time; `stop` writes the full report to `GameData/zz_DebugBridge/PluginData`), `log`, `shot <path> [png]`, `dumptex`, `rec`, `quit`.

`newgame` creates a sandbox save and refuses to overwrite an existing one unless you add `force`.

## Security

The bridge is a debugging tool with full control over the game: `get`/`set`/`obj`/`mj call` reach arbitrary fields and methods through reflection, and `shot`/`editor save` write files wherever they are told. It binds to the loopback interface only, has no authentication, and any local process can connect while the game is running. Don't keep it installed in a game you don't want scripted.

## License

MIT — see [LICENSE](LICENSE).
