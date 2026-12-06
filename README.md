# melvor-agent-bridge

A read-only, agent-first interface to the **Linux build** of Melvor Idle 2 (Steam Early Access).
It runs inside the game and answers small JSON queries over a unix socket, so scripts and agents can read the
game's live state without screenshots or clicking.

Phase 1, this version: **read only**. `GET /health`, `GET /state`, `GET /events`. There is no code that changes
the game in this build (a test enforces it). Writes are designed in [docs/phase3-actions.md](docs/phase3-actions.md)
and are not built.

Licence: **MIT** (permissive and the norm for game tooling, so anyone can read, fork and audit it; see `LICENSE`).
Not affiliated with Games By Malcs or Jagex. See `NOTICE.md`: no game code, DLLs, decompiled source, data or art
are in this repository or its payload.

## How loading works

Melvor Idle 2 is a Godot 4.7 (.NET) game. Godot reads an `override.cfg` next to the executable, which may override
project settings. Ours sets one:

    [dotnet]
    project/assembly_name="MelvorAgentBridge"

Godot then loads `data_MelvorAgentBridge_linuxbsd_x86_64/MelvorAgentBridge.dll` (with the self-contained .NET
runtime in that folder, the same 10.0.15 the game ships; byte-identical to the game's copy) and calls its
`GodotPlugins.Game.Main.InitializeFromGameProject` (`godotsharp_game_main_init`) in place of the game's.
The bridge:

1. installs an assembly resolver for the game's own `data_GamesByMalcs.Melvor2_linuxbsd_x86_64/`;
2. makes the same four calls the game's generated entry point makes (DllImport resolver, `NativeFuncs.Initialize`,
   `ManagedCallbacks.Create`, `ScriptManagerBridge.LookupScriptsInAssembly(<game assembly>)`), so the game starts
   unchanged (`tests/Verify` compares the IL call sequence with the game's);
3. on the first frame, hooks `SceneTree.ProcessFrame` and starts the socket server.

If anything about the bridge fails, the game still runs: every entry point catches everything, and the frame
handler switches itself off after repeated errors. The same mechanism is used by the Windows-only Melvor Mod Loader;
this is an independent implementation for Linux.

## Install / uninstall (on the gaming machine, game closed)

    scripts/package.sh            # on the build machine: builds, runs both test suites, writes payload/
    payload/install.sh --dry-run  # shows exactly what it will do
    payload/install.sh [--kill-switch ~/melvor-bot/mod-disabled]

`install.sh` refuses while the game runs, verifies the payload checksums and that the bundled runtime matches the
game's, backs up the save folder (`steam/`, `device_settings/`) to a read-only copy under
`${XDG_STATE_HOME:-~/.local/state}/melvor-agent/backups/` and verifies the copy, writes a config with the game
assembly's SHA-256 if none exists, then adds **two items** to the game folder:

- `override.cfg`
- `data_MelvorAgentBridge_linuxbsd_x86_64/`

No existing game file is changed, and save files are never written. Start the game from Steam afterwards.
**Uninstall:** `payload/uninstall.sh` (game closed) or delete those two items. Steam's "verify files" does not need
to be run.

## Using it

    payload/melvorctl health
    payload/melvorctl state                       # ~1-2 KB summary
    payload/melvorctl state --fields bank,astrology
    payload/melvorctl events --since 0            # then pass back "next"
    curl --unix-socket ~/.local/state/melvor-agent/melvor-agent.sock http://localhost/health

- `GET /health`: mod and game version, game loaded, offline-progress flag, version gate (expected vs actual
  SHA-256 and the reason when closed), kill switch files and whether one is present, `writes: "not_built"`.
- `GET /state[?fields=summary,bank,astrology,currencies,all]`: active actions with seconds left in the current
  cycle, gold, bank used/max, counts for configured `key_items`, every skill `[level, xp]`, the studied
  constellation's knowledge and node counts `[unlocked, available, total]` with the next node's knowledge.
  Detail fields add every bank stack, every constellation, every currency. Ids drop the `MelvorBase:` prefix.
- `GET /events?since=<cursor>[&max=N]`: ring buffer (512) of `action_started`, `action_stopped`, `level_up`,
  `astrology_studying`, `astrology_minor_unlocked`, `astrology_major_unlocked`, `character_opened`, fed by the
  game's own events. Returns `next` to pass as the next cursor and `truncated` if events were dropped.

All game reads run on Godot's main thread (queued, at most 4 per frame, 3 s timeout, refused while the game
computes offline progress).

## Transport and auth

HTTP/1.1 over a unix domain socket. **Filesystem permissions are the auth**: the socket's directory is created
0700 and the socket 0600, so only the user who runs the game can connect. No TCP port, no token. A stale socket is
removed at start; a live one (another instance) is left alone.

Default path: `${XDG_STATE_HOME:-~/.local/state}/melvor-agent/melvor-agent.sock`. Not `$XDG_RUNTIME_DIR`: Steam
runs the game inside the pressure-vessel container, where `/run/user/<uid>` is a private tmpfs holding only a few
forwarded sockets, so a socket created there is invisible to the host. `$HOME` is shared with the host.

## Safety

- **Version gate (fail closed):** the SHA-256 of `GamesByMalcs.Melvor2.dll` must equal `expected_game_sha256` in
  the config. On a mismatch (a game update) or a missing value, only `/health` answers, with the reason; every
  other endpoint returns 409. After checking a new build, re-run `install.sh --update-hash`.
- **Kill switch:** if any file in `kill_switch_files` exists, all writes are refused (none exist in phase 1;
  `/health` reports the switch now so callers can rely on it).
- **Read only:** GET only; POST is 405; `tests/Verify` fails if the bridge references any state-changing game
  member.
- Never touches save files or `user://`; logs to `${XDG_STATE_HOME:-~/.local/state}/melvor-agent/bridge.log`.

## Configuration

`$MELVOR_AGENT_CONFIG`, else `${XDG_CONFIG_HOME:-~/.config}/melvor-agent/config.json`; every key optional
(`packaging/config.example.json`): `expected_game_sha256`, `socket_path`, `log_path`, `kill_switch_files`,
`key_items`. `MELVOR_AGENT_SOCKET` overrides the socket path. No paths, ids or secrets are compiled in.

## Building

Needs the .NET 10 SDK. Copy two files from **your own** install's
`data_GamesByMalcs.Melvor2_linuxbsd_x86_64/` into `ref/` (git-ignored, compile-time only, never redistributed):
`GamesByMalcs.Melvor2.dll`, `GodotSharp.dll` (optionally `GamesByMalcs.Melvor2.runtimeconfig.json` for the runtime
version check). Then `scripts/package.sh`.

Tests (no game needed):
- `tests/Verify`: entry-point type/method/`EntryPoint` and signature match the game's; the bootstrap's IL call
  sequence equals the game's entry point; every member reference resolves in `ref/`; the `UnsafeAccessor` target
  exists; no state-changing member is referenced; `override.cfg` name, runtime version and data folder names
  line up.
- `tests/Smoke`: socket permissions, stale/live socket handling, routing, 405/404/400, version gate open/closed,
  kill-switch reporting, `/state` timing out cleanly without a main loop, `melvorctl`.

## Layout

    src/MelvorAgentBridge/   Entry (Godot entry point), Bootstrap (game hand-off), BridgeHost (routes),
                             UnixHttpServer, FramePump (main thread), GameLocator, StateReader, EventFeed,
                             VersionGate, BridgeConfig, Log
    tests/Verify, tests/Smoke
    scripts/                 package.sh, install.sh, uninstall.sh, melvorctl
    packaging/               override.cfg, config.example.json
    docs/phase3-actions.md   write design (not built)

## Risks you accept by using it

Jagex's Terms (section 6) forbid automation tools and bots and reverse engineering; their anti-cheat clause covers
online connections, and the game signs in to cloud services at start. This is a solo, single-player use on the
player's own machine; use is at your own risk. Game updates change the assembly: the version gate keeps the bridge
closed until you check and re-approve.
