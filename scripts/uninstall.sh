#!/usr/bin/env bash
# Remove melvor-agent-bridge from the game folder: deletes override.cfg (only if it is ours) and
# data_MelvorAgentBridge_linuxbsd_x86_64/ (only if it carries our marker). Leaves config, logs and save backups.
# Refuses to run while the game is running.
set -euo pipefail
NAME=MelvorAgentBridge
DATA="data_${NAME}_linuxbsd_x86_64"
GAME_DIR="${MELVOR_GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/Melvor Idle 2}"
DRY=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --game-dir) GAME_DIR="$2"; shift 2;;
    --dry-run) DRY=1; shift;;
    -h|--help) echo "usage: uninstall.sh [--game-dir DIR] [--dry-run]"; exit 0;;
    *) echo "unknown option: $1" >&2; exit 2;;
  esac
done
run() { if [[ $DRY == 1 ]]; then printf 'would run:'; printf ' %q' "$@"; echo; else "$@"; fi; }
if pgrep -f -- "/MelvorIdle2.x86_64" >/dev/null 2>&1; then
  echo "uninstall.sh: Melvor Idle 2 is running. Quit the game first." >&2; exit 1
fi
removed=0
if [[ -f "$GAME_DIR/override.cfg" ]]; then
  if grep -q "melvor-agent-bridge" "$GAME_DIR/override.cfg"; then run rm -f "$GAME_DIR/override.cfg"; removed=$((removed+1))
  else echo "override.cfg is not ours; left alone."; fi
fi
if [[ -d "$GAME_DIR/$DATA" ]]; then
  if [[ -e "$GAME_DIR/$DATA/.melvor-agent-bridge" ]]; then run rm -rf "$GAME_DIR/$DATA"; removed=$((removed+1))
  else echo "$DATA has no marker; left alone."; fi
fi
echo "removed $removed item(s). The game starts unmodified next time."
