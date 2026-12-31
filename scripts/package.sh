#!/usr/bin/env bash
# Build the bridge and assemble payload/ (git-ignored): the data folder, override.cfg, the laptop scripts.
# Needs the .NET 10 SDK and the game's two managed DLLs copied into ref/ (see README "Building").
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
NAME=MelvorAgentBridge
DATA="data_${NAME}_linuxbsd_x86_64"
for f in GamesByMalcs.Melvor2.dll GodotSharp.dll; do
  [[ -f "$ROOT/ref/$f" ]] || { echo "missing ref/$f: copy it from your game's data_GamesByMalcs.Melvor2_linuxbsd_x86_64/" >&2; exit 1; }
done
dotnet build "$ROOT/src/$NAME/$NAME.csproj" -c Release -nologo -v q
dotnet run --project "$ROOT/tests/Runout" -c Release -- "$ROOT"
dotnet run --project "$ROOT/tests/Verify" -c Release -- "$ROOT"
dotnet run --project "$ROOT/tests/Smoke" -c Release -- "$ROOT"
OUT="$ROOT/payload"
rm -rf "$OUT"
mkdir -p "$OUT/$DATA"
cp -a "$ROOT/src/$NAME/bin/Release/net10.0/linux-x64/." "$OUT/$DATA/"
# Never ship the game's own assemblies.
for f in GamesByMalcs.Melvor2.dll GodotSharp.dll; do
  if [[ -e "$OUT/$DATA/$f" ]]; then echo "refusing: $f ended up in the payload" >&2; exit 1; fi
done
echo "melvor-agent-bridge payload; safe to delete this folder to uninstall" > "$OUT/$DATA/.melvor-agent-bridge"
cp "$ROOT/packaging/override.cfg" "$ROOT/packaging/config.example.json" "$OUT/"
cp "$ROOT/scripts/install.sh" "$ROOT/scripts/uninstall.sh" "$ROOT/scripts/melvorctl" "$OUT/"
( cd "$OUT" && find . -type f ! -name MANIFEST.sha256 -print0 | sort -z | xargs -0 sha256sum > MANIFEST.sha256 )
echo "payload ready: $OUT ($(du -sh "$OUT" | cut -f1))"
