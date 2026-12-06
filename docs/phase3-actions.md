# Phase 3 design: the action allowlist (BUILT in 0.2.0)

Status: built in `src/MelvorAgentBridge/Writes/` (owner approved writes on 2026-12-05). The README "Writes" section
is the reference; this file keeps the original design. Differences from the design below:

- `/skill/start` takes `{skill, target|recipe|action, location?, stop_after?}`; `stop_after` (seconds) is one pending
  stop checked every frame, cancelled by any new start/stop, kill switch or character change.
- `/astrology/unlock` takes `node` optional (omitted = every node affordable now) instead of `"ready"`.
- `/shop/buy` is a deny list (owner-only categories and ids, gear, non-gold currencies) plus a required `max_gold`
  and a 2,000,000 gp config cap, not a category allowlist. Cookstations, fire pits, wine, Unlock Bonfire, Farmhand
  and bank slots are refused.
- `/bank/sell` is a deny list (Mahogany logs, equipment except configured spares with keep >= 1) plus a qty cap,
  not a `sellable.json` allowlist.
- `tests/Verify` now checks an allowlist of write members (and that they are only called from `Writes/`) instead of
  forbidding all of them.

## Shape

- **An allowlist of named endpoints. There is no generic `/action`.** Each endpoint maps to one game call,
  with its own argument schema, checks and cap.
- Every write takes `dry_run` (default **true**). A dry run runs every check and returns what would happen.
- Every write appends one line to `audit.jsonl` (time, endpoint, args, dry_run, checks, result, state delta)
  in the state dir, before and after the call.
- Writes run on the main thread through the same pump, one per frame, never while the game computes
  offline progress, never with no character open.
- Writes are refused (HTTP 423) when any kill-switch file exists (our deployment: `~/melvor-bot/mod-disabled`)
  or when the version gate is closed.

## Planned endpoints (each a separate, reviewable change)

| Endpoint | Game call | Checks | Cap |
|---|---|---|---|
| `POST /astrology/study {constellation}` | `AstrologyActionComponent.StudyConstellation` | requirements met; refuses if it is already studied (the call toggles off) | 1 per call |
| `POST /astrology/unlock {constellation, node or "ready"}` | `ActiveAstrologyConstellation.UnlockMinorNode / UnlockMajorNode` | the game's own checks, plus node in that constellation | 16 nodes per call |
| `POST /skill/start {skill, target}` | per-skill select call (`SelectTree`, `SelectRock`, `SetCurrentLocation`+`SelectRecipe`, artisan `SelectRecipe`+`TryStart`, `SelectCourse`) | skill on the allowlist; `Requirements.AreMet`; never select the running target (toggle) | 1 per call |
| `POST /skill/stop` | `ActiveActionManager.TryStopActive(false)` | none beyond the gate | 1 per call |
| `POST /shop/buy {purchase, qty}` | `ShopComponent.ProcessPurchase` | category allowlist (non-combat skill upgrades, toolbelt, skill outfit); requirements; affordability | gold ceiling per call (config), qty <= 1 for upgrades |
| `POST /bank/sell {item, qty, keep}` | `ItemSales.GetItemStats` + `SellItem` + `Destroy` | item on `sellable.json` allowlist; never locked or placeholder stacks; `keep` honored | qty and gold ceiling per call |

## Never (compiled deny-list, not configurable over the socket)

- Combat of any kind (areas, dungeons, slayer), thieving, equipment and loadouts, prayers, spells, food.
- Settings, the debug menu, modifiers/bonuses, `SetXp`, `AddQuantity`, ticking the game.
- Bank-slot purchases, Farmhand and other account-wide buys, combat gear and combat upgrades.
- Selling Mahogany, any equipment item, or the last Adamant Defender (spare defenders above 1 only).
- Farming plots (the game's own automations handle them).
- Anything while the version gate is closed: a game update fails closed until a human re-runs
  `install.sh --update-hash` after checking the new build.

## Interface sketch (illustrative, not compiled)

    interface IAllowedWrite {
        string Route { get; }                         // e.g. "/astrology/unlock"
        Result Check(Game g, JsonElement args);       // pure: no game changes
        Result Apply(Game g, JsonElement args);       // main thread only, after Check passed
        int MaxPerCall { get; }
    }
