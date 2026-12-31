# melvor-agent-bridge

An agent-first interface to the **Linux build** of Melvor Idle 2 (Steam Early Access).
It runs inside the game and answers small JSON requests over a unix socket, so scripts and agents can read the
game's live state, and make a short list of player-level changes, without screenshots or clicking.

Version 0.3.0 (state schema 2: `active[].runout` and `action_stopped.reason`; rebuilt for the Dec 18 game update: Godot 4.8, .NET 10.0.16): reads `GET /health`, `GET /state`, `GET /events`, plus **six allowlisted writes**
(`POST /astrology/study`, `/astrology/unlock`, `/skill/start`, `/skill/stop`, `/shop/buy`, `/bank/sell`). Every
write is a dry run unless the body says `"dry_run": false`, every call is audited, and `tests/Verify` fails the
build if any other state-changing game member is referenced. See "Writes" below.

Licence: **MIT** (permissive and the norm for game tooling, so anyone can read, fork and audit it; see `LICENSE`).
Not affiliated with Games By Malcs or Jagex. See `NOTICE.md`: no game code, DLLs, decompiled source, data or art
are in this repository or its payload.

## How loading works

Melvor Idle 2 is a Godot 4.8 (.NET) game. Godot reads an `override.cfg` next to the executable, which may override
project settings. Ours sets one:

    [dotnet]
    project/assembly_name="MelvorAgentBridge"

Godot then loads `data_MelvorAgentBridge_linuxbsd_x86_64/MelvorAgentBridge.dll` (with the self-contained .NET
runtime in that folder, the same 10.0.16 the game ships; byte-identical to the game's copy) and calls its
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
Upgrading: run the new payload's `install.sh` the same way (game closed); it replaces the data folder and keeps
the config. Going back to the read-only 0.1.0: run the old payload's `install.sh`.
**Uninstall:** `payload/uninstall.sh` (game closed) or delete those two items. Steam's "verify files" does not need
to be run.

## Using it

    payload/melvorctl health
    payload/melvorctl state                       # ~1-2 KB summary
    payload/melvorctl state --fields bank,astrology
    payload/melvorctl events --since 0            # then pass back "next"
    curl --unix-socket ~/.local/state/melvor-agent/melvor-agent.sock http://localhost/health

- `GET /health`: mod and game version, `state_schema`, game loaded, offline-progress flag, version gate (expected vs actual
  SHA-256 and the reason when closed), kill switch files and whether one is present, `writes: "allowlist"`.
- `GET /state[?fields=summary,bank,astrology,currencies,all]`: `state_schema` (2), active actions with seconds left in the current
  cycle, gold, bank used/max, counts for configured `key_items`, every skill `[level, xp]`, the studied
  constellation's knowledge and node counts `[unlocked, available, total]` with the next node's knowledge.
  Detail fields add every bank stack, every constellation, every currency. Ids drop the `MelvorBase:` prefix.
  Each `active[]` entry also has `runout`:
  `{crafts_left, limiting_input, inputs:[{id, have, per_craft}], eta_s}`, or `null` when there is no input cap
  (Woodcutting, Mining, Fishing without a readable bait cost, Agility, Astrology, combat) or a cost cannot be read.
  `crafts_left` is the guaranteed lower bound `min(floor(have / per_craft))` from the live recipe costs and bank
  counts. Input preservation is ignored because it can only make the batch last longer. `limiting_input` is the
  first input that reaches that minimum. `eta_s` is `cycle_s_left + (remaining_steps-1)×interval + (crafts_left-1)×steps×interval`
  using the recipe's effective interval and Steps. Step-skip is not applied (that would be an estimate), so a
  skip can finish sooner. `eta_s` is `null` when interval, Steps, remaining steps of the current craft, or
  `cycle_s_left` cannot be read. A 1-step recipe always has one step left. Multi-step recipes currently report
  `eta_s: null` unless remaining steps of the craft in progress can be read; `crafts_left` is still set.
  Herblore is multi-stage, so `eta_s` is `null`. Currency costs are included in `inputs` when the recipe has them.
- `GET /events?since=<cursor>[&max=N]`: ring buffer (512) of `action_started`, `action_stopped`, `level_up`,
  `astrology_studying`, `astrology_minor_unlocked`, `astrology_major_unlocked`, `character_opened`, fed by the
  game's own events. `action_stopped` includes `reason`: `out_of_inputs` when the recipe cannot pay for another
  craft, `user_stopped` when a stop was queued or `/skill/stop` ran, otherwise `unknown`. Returns `next` to pass
  as the next cursor and `truncated` if events were dropped.

All game reads run on Godot's main thread (queued, at most 4 per frame, 3 s timeout, refused while the game
computes offline progress).

## Writes

Six named endpoints, nothing generic (there is no `/action`). Each takes a JSON object; unknown keys are a 400.

| Endpoint | Body | Game call | Notes |
|---|---|---|---|
| `POST /astrology/study` | `{constellation}` | `AstrologyActionComponent.StudyConstellation` | no-op if already studying it (the call would toggle it off); starts it if studied but idle |
| `POST /astrology/unlock` | `{constellation, node?}` | `ActiveAstrologyConstellation.UnlockMinorNode / UnlockMajorNode` | no `node`: every node affordable by knowledge now (max 16); returns `unlocked` and `failed` |
| `POST /skill/start` | `{skill, target \| recipe \| action, location?, stop_after?}` | `SelectTree`, `SelectRock`, `SetCurrentLocation`+`SelectRecipe`, crafting `SelectRecipe`+`TryStart`, `SelectCourse`, hunting `SelectLocation`+`SelectAnimal`+`StartTracking`, astrology via study | non-combat skills only; no-op if that target already runs; refuses missing materials or (hunting) no trap chosen; if the game does not start it, the previous recipe of the same skill is restored |
| `POST /skill/stop` | `{force?}` | `ActiveActionManager.TryStopActive(force)` | default `force:false` (ends after the current cycle) |
| `POST /shop/buy` | `{purchase_id, qty?, max_gold}` | `ShopComponent.ProcessPurchase` | `max_gold` required; `qty` default and cap 1 |
| `POST /bank/sell` | `{item, qty, keep?}` | `ItemSaleComponent.GetItemStats` + `SellItem` (+ `Destroy`) | returns gold before/after and counts before/after |

Every answer: `{ok, code, endpoint, dry_run, applied, noop, audit_id, rule?, message?, checks[], would{}, result?}`.
HTTP status: 200 allowed (dry run, no-op or applied), 400 bad arguments, 403 a rail refuses it (`rule` says which;
`needs_owner` = the owner's call), 404 unknown id, 409 version gate closed or no character open, 422 the game state
does not allow it now (requirements, cost, knowledge) or the game refused, 423 kill switch, 503 busy / held through
offline progress, 504 timeout (cancelled, never applied later).

### Rails (enforced in the bridge, compiled in; config can only extend deny lists or lower caps)

- **Dry run by default.** `dry_run` defaults to `true`; it runs every check and returns `would`, and changes nothing.
- **Order of checks:** route allowlist, strict args, kill switch, version gate, then on the main thread: character
  open, endpoint checks, (dry run stops here), kill switch again, audit "intent", game call, audit "result".
- **Audit:** `${XDG_STATE_HOME:-~/.local/state}/melvor-agent/audit.jsonl` (mode 0600, `audit_path` to move it).
  Every call, dry or real, accepted or refused, one JSON line. A real write writes "intent" before the game call
  and "result" after. If the audit cannot be written, the write is refused.
- **Main thread, one write per frame**, never while the game computes offline progress: a write is held in the
  queue until offline progress ends, and cancelled (never applied later) if that outlasts the 5 s wait.
- **Kill switch:** any file in `kill_switch_files` refuses every write (423), dry runs included. Reads keep working.
- **Version gate:** a different game build refuses every write (409) until `install.sh --update-hash`.
- **Skills:** only Woodcutting, Mining, Fishing, Firemaking, Cooking, Smithing, Crafting, Fletching, Runecrafting,
  Herblore, Beastcrafting, Agility, Hunting, Astrology. Thieving refused (off), Farming refused (in-game
  automations own it), combat skills refused, never any combat call. Requirements must be met.
- **Shop:** refused (403 `needs_owner`): bank slots, combat upgrades, Slayer, quest rewards, Thieving, Farmhand,
  cookstations, fire pits, wine, Unlock Bonfire, loadouts/auto-eat/permits/combat toolbelt, anything that provides
  gear or food, anything costing a non-gold currency, anything in `shop_deny_ids`. Cost over the call's
  `max_gold` or over `shop_max_gold_per_call` (default 2,000,000 gp) refused. Not affordable or requirements unmet:
  422. An owned upgrade is a no-op.
- **Sell:** Mahogany logs never; any equipment/weapon/toolbelt item never, except spares listed in
  `sell_gear_keep` (default `{"AdamantDefender": 1}`; the last one is always kept, a configured keep is at least 1);
  `sell_deny_ids` extends the list; `qty` capped by `sell_max_qty_per_call` (default 10,000); locked stacks and
  selling more than held (or below `keep`) refused.
- **stop_after** (seconds, `/skill/start`): one pending stop; when due it stops the action only if that action
  still runs the same target and the kill switch is off and the gate open; any new start/stop or a character change
  cancels it. Audited as `/skill/start#stop_after`. Remember the game is then idle.
- **Never:** write save files, equip, change settings, start combat, tend farming plots, pick traps, open/bury items.

### Examples

    payload/melvorctl study Ko                          # dry run: what would happen
    payload/melvorctl study Ko --yes                    # really study Ko
    payload/melvorctl unlock Ko --yes                   # every node affordable now
    payload/melvorctl start Fishing RawSeaBream --location LemvorPier --stop-after 3600 --yes
    payload/melvorctl start Smithing AdamantiteBar      # dry run: checks requirements and materials
    payload/melvorctl stop --yes
    payload/melvorctl buy RuneAxeHead --max-gold 150000 --yes
    payload/melvorctl sell AdamantDefender 100 --yes    # refused if it would leave fewer than 1
    curl --unix-socket ~/.local/state/melvor-agent/melvor-agent.sock -H 'Content-Type: application/json' \
         -d '{"constellation":"Ko","dry_run":true}' http://localhost/astrology/study

Ids may be short (`Ko`) or full (`MelvorBase:Ko`). `melvorctl` writes default to a dry run unless `--yes`.
`/events` also carries `purchase`, `item_sold` and the bridge's own `write_start`, `write_stop`, `write_unlock`,
`write_purchase`, `write_sell` events.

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
- **Kill switch:** if any file in `kill_switch_files` exists, all writes are refused (`/health` reports it).
- **Write allowlist:** `tests/Verify` fails if the bridge references a state-changing game member that is not on
  its allowlist, any member of a combat/thieving/farming/equipment/settings type, or calls a write from outside
  `Writes/`. See "Writes" for the rails.
- Never touches save files or `user://`; logs to `${XDG_STATE_HOME:-~/.local/state}/melvor-agent/bridge.log`.

## Configuration

`$MELVOR_AGENT_CONFIG`, else `${XDG_CONFIG_HOME:-~/.config}/melvor-agent/config.json`; every key optional
(`packaging/config.example.json`): `expected_game_sha256`, `socket_path`, `log_path`, `kill_switch_files`,
`key_items`, and for writes `audit_path`, `shop_max_gold_per_call`, `shop_max_qty`, `shop_deny_ids`,
`sell_max_qty_per_call`, `sell_deny_ids`, `sell_gear_keep`. `MELVOR_AGENT_SOCKET` overrides the socket path. No paths, ids or secrets are compiled in.

## Building

Needs the .NET 10 SDK. Copy two files from **your own** install's
`data_GamesByMalcs.Melvor2_linuxbsd_x86_64/` into `ref/` (git-ignored, compile-time only, never redistributed):
`GamesByMalcs.Melvor2.dll`, `GodotSharp.dll` (optionally `GamesByMalcs.Melvor2.runtimeconfig.json` for the runtime
version check). Then `scripts/package.sh`.

Tests (no game needed):
- `tests/Runout`: pure run-out math for a 1-input recipe, a multi-input recipe, and the null gathering case;
  eta_s from interval × Steps; stop-reason mapping. Does not load the game.
- `tests/Verify`: entry-point type/method/`EntryPoint` and signature match the game's; the bootstrap's IL call
  sequence equals the game's entry point; every member reference resolves in `ref/`; the `UnsafeAccessor` target
  exists; every allowlisted write member exists in `ref/` with its parameter count; no other state-changing
  member and nothing from combat/thieving/farming/equipment/settings is referenced; write calls only from
  `Writes/`; the write routes are exactly the six; no source writes a `.sav`; `override.cfg` name, runtime version
  and data folder names line up.
- `tests/Smoke`: socket permissions, stale/live socket handling, routing, 405/404/400, version gate open/closed,
  `/state` timing out cleanly without a main loop; every rail rule (skills, shop, sell) as a unit test; the write
  dispatcher with a fake endpoint (dry-run no-op, intent/result audit, refusals audited, kill switch before and
  while queued, version gate, no character, held during offline progress then run, cancelled after timeout, one
  write per frame, no audit no write); the real endpoints refused by kill switch/gate and audited; `melvorctl`
  writes default to dry run, `--yes` sends `dry_run:false`.

## Layout

    src/MelvorAgentBridge/   Entry (Godot entry point), Bootstrap (game hand-off), BridgeHost (routes),
                             UnixHttpServer, FramePump (main thread), GameLocator, StateReader, EventFeed,
                             RunoutMath (pure), RunoutReader, VersionGate, BridgeConfig, Log
    src/MelvorAgentBridge/Writes/  Rails (pure rules), WriteDispatcher (checks, audit, queue), Audit,
                             GameWrites (the six endpoints, the only game write calls), StopAfter
    tests/Runout, tests/Verify, tests/Smoke
    scripts/                 package.sh, install.sh, uninstall.sh, melvorctl
    packaging/               override.cfg, config.example.json
    docs/phase3-actions.md   write design (built in 0.2.0; differences listed there)

## Risks you accept by using it

Jagex's Terms (section 6) forbid automation tools and bots and reverse engineering; their anti-cheat clause covers
online connections, and the game signs in to cloud services at start. This is a solo, single-player use on the
player's own machine; use is at your own risk. Game updates change the assembly: the version gate keeps the bridge
closed until you check and re-approve.
