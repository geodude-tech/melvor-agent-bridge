#!/usr/bin/env bash
# Install melvor-agent-bridge into the Linux build of Melvor Idle 2.
# Adds exactly two items to the game folder: override.cfg and data_MelvorAgentBridge_linuxbsd_x86_64/.
# Changes no existing game file. Backs up the save folder first (a copy; the originals are only read).
# Refuses to run while the game is running. Run from the payload folder made by scripts/package.sh.
set -euo pipefail

NAME=MelvorAgentBridge
DATA="data_${NAME}_linuxbsd_x86_64"
MARK=".melvor-agent-bridge"
HERE="$(cd "$(dirname "$0")" && pwd)"
GAME_DIR="${MELVOR_GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/Melvor Idle 2}"
USER_DATA="${XDG_DATA_HOME:-$HOME/.local/share}/Games By Malcs/Melvor Idle 2"
CONF_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/melvor-agent"
STATE_DIR="${XDG_STATE_HOME:-$HOME/.local/state}/melvor-agent"
PAYLOAD="$HERE"
KILL_SWITCH=""
DRY=0
UPDATE_HASH=0

usage() {
  cat <<U
usage: install.sh [--game-dir DIR] [--payload DIR] [--kill-switch FILE] [--update-hash] [--dry-run]
  --game-dir     game folder (default: \$MELVOR_GAME_DIR or ~/.local/share/Steam/steamapps/common/Melvor Idle 2)
  --payload      folder holding $DATA and override.cfg (default: this script's folder)
  --kill-switch  extra kill-switch file to list in a new config (the default one is $CONF_DIR/disabled)
  --update-hash  set expected_game_sha256 in an existing config to the installed game's hash
  --dry-run      print what would happen, change nothing
U
}
while [[ $# -gt 0 ]]; do
  case "$1" in
    --game-dir) GAME_DIR="$2"; shift 2;;
    --payload) PAYLOAD="$2"; shift 2;;
    --kill-switch) KILL_SWITCH="$2"; shift 2;;
    --update-hash) UPDATE_HASH=1; shift;;
    --dry-run) DRY=1; shift;;
    -h|--help) usage; exit 0;;
    *) echo "unknown option: $1" >&2; usage; exit 2;;
  esac
done
run() { if [[ $DRY == 1 ]]; then printf 'would run:'; printf ' %q' "$@"; echo; else "$@"; fi; }
die() { echo "install.sh: $*" >&2; exit 1; }

# 1. never while the game runs
if pgrep -f -- "/MelvorIdle2.x86_64" >/dev/null 2>&1; then
  die "Melvor Idle 2 is running. Quit the game first (this script never closes it)."
fi

# 2. sanity checks
GAME_DATA="$GAME_DIR/data_GamesByMalcs.Melvor2_linuxbsd_x86_64"
[[ -x "$GAME_DIR/MelvorIdle2.x86_64" ]] || die "game executable not found in: $GAME_DIR"
[[ -f "$GAME_DATA/GamesByMalcs.Melvor2.dll" ]] || die "game data folder not found: $GAME_DATA"
[[ -f "$PAYLOAD/$DATA/$NAME.dll" && -f "$PAYLOAD/$DATA/libhostfxr.so" && -f "$PAYLOAD/override.cfg" ]] || die "payload incomplete in: $PAYLOAD (run scripts/package.sh)"
if [[ -f "$PAYLOAD/MANIFEST.sha256" ]]; then ( cd "$PAYLOAD" && sha256sum --quiet -c MANIFEST.sha256 ) || die "payload does not match its MANIFEST.sha256"; fi
ver() { python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["runtimeOptions"]["includedFrameworks"][0]["version"])' "$1"; }
GV="$(ver "$GAME_DATA/GamesByMalcs.Melvor2.runtimeconfig.json")"; PV="$(ver "$PAYLOAD/$DATA/$NAME.runtimeconfig.json")"
[[ "$GV" == "$PV" ]] || die ".NET runtime mismatch: game ships $GV, payload bundles $PV. Rebuild with RuntimeFrameworkVersion=$GV."
if [[ -e "$GAME_DIR/override.cfg" ]] && ! grep -q "melvor-agent-bridge" "$GAME_DIR/override.cfg"; then
  die "$GAME_DIR/override.cfg exists and is not ours; not touching it."
fi
if [[ -e "$GAME_DIR/$DATA" && ! -e "$GAME_DIR/$DATA/$MARK" ]]; then
  die "$GAME_DIR/$DATA exists without our marker; not touching it."
fi
GAME_SHA="$(sha256sum "$GAME_DATA/GamesByMalcs.Melvor2.dll" | cut -d' ' -f1)"

# 3. back up the saves: copy only, then make the copy read-only. The originals are never written.
if [[ -d "$USER_DATA" ]]; then
  BK="$STATE_DIR/backups/$(date +%Y%m%d-%H%M%S)"
  run mkdir -p "$BK"
  for sub in steam device_settings; do
    [[ -d "$USER_DATA/$sub" ]] && run cp -a "$USER_DATA/$sub" "$BK/"
  done
  if [[ $DRY == 0 ]]; then
    a="$(cd "$USER_DATA" && find steam -type f -name '*.sav' -print0 2>/dev/null | sort -z | xargs -0 -r sha256sum)"
    b="$(cd "$BK" && find steam -type f -name '*.sav' -print0 2>/dev/null | sort -z | xargs -0 -r sha256sum)"
    [[ "$a" == "$b" ]] || die "save backup verification failed; nothing installed. Backup at $BK"
    chmod -R a-w "$BK"
    echo "saves backed up (read-only copy): $BK"
  fi
else
  echo "no save folder at $USER_DATA; skipping backup"
fi

# 4. config (never overwritten silently)
CONF="$CONF_DIR/config.json"
if [[ ! -f "$CONF" ]]; then
  run mkdir -p "$CONF_DIR"
  KS="[\"~/.config/melvor-agent/disabled\"${KILL_SWITCH:+, \"$KILL_SWITCH\"}]"
  if [[ $DRY == 1 ]]; then echo "would write $CONF with expected_game_sha256=$GAME_SHA kill_switch_files=$KS"
  else
    umask 077
    printf '{\n  "expected_game_sha256": "%s",\n  "kill_switch_files": %s\n}\n' "$GAME_SHA" "$KS" > "$CONF"
    echo "wrote $CONF"
  fi
else
  CUR="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1])).get("expected_game_sha256",""))' "$CONF")"
  if [[ "$CUR" != "$GAME_SHA" ]]; then
    if [[ $UPDATE_HASH == 1 ]]; then
      run python3 - "$CONF" "$GAME_SHA" <<'P'
import json, sys
p, h = sys.argv[1], sys.argv[2]
c = json.load(open(p)); c["expected_game_sha256"] = h
open(p, "w").write(json.dumps(c, indent=2) + "\n")
P
    else
      echo "note: config expects game sha256 $CUR but the installed game is $GAME_SHA."
      echo "      The bridge will stay read-closed (health only) until you re-run with --update-hash."
    fi
  fi
fi

# 5. the two items (staged, then moved into place)
run rm -rf "$GAME_DIR/$DATA.installing"
run cp -a "$PAYLOAD/$DATA" "$GAME_DIR/$DATA.installing"
[[ $DRY == 1 ]] || touch "$GAME_DIR/$DATA.installing/$MARK"
run rm -rf "$GAME_DIR/$DATA"
run mv "$GAME_DIR/$DATA.installing" "$GAME_DIR/$DATA"
run cp "$PAYLOAD/override.cfg" "$GAME_DIR/override.cfg"
run mkdir -p "$STATE_DIR"
if [[ $DRY == 0 ]]; then
  printf '%s\n%s\n' "$GAME_DIR/override.cfg" "$GAME_DIR/$DATA" > "$STATE_DIR/installed-items.txt"
fi
[[ $DRY == 1 ]] && { echo "Dry run: nothing was changed."; exit 0; }
echo "Done. Added: $GAME_DIR/override.cfg and $GAME_DIR/$DATA/"
echo "Next: start the game from Steam, then: $HERE/melvorctl health"
echo "Undo: $HERE/uninstall.sh (or delete those two items)."
