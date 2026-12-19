#!/usr/bin/env bash
set -euo pipefail

VERSION="${1:-0.1.0}"
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
NAME="SE2WheelControls"

dotnet build "$SCRIPT_DIR/$NAME.csproj" -c Release --nologo -v q

DIST="$SCRIPT_DIR/dist"
STAGE="$DIST/stage"
rm -rf "$STAGE"
mkdir -p "$STAGE"

cp "$SCRIPT_DIR/bin/Release/$NAME.dll" "$STAGE/"
cp "$SCRIPT_DIR/bin/Release/0Harmony.dll" "$STAGE/"
cp "$SCRIPT_DIR/tools/launch.cmd" "$STAGE/"
cp "$SCRIPT_DIR/tools/launch.ps1" "$STAGE/"
cp "$SCRIPT_DIR/tools/find-game.ps1" "$STAGE/"
cp "$SCRIPT_DIR/0Harmony-LICENSE.txt" "$STAGE/"
cp "$SCRIPT_DIR/README.md" "$STAGE/"

GAME2_DIR="${SE2_GAME_DIR:-}"
if [[ -z "$GAME2_DIR" && -f "$SCRIPT_DIR/Game2Dir.local.props" ]]; then
    GAME2_DIR="$(sed -n 's/.*<Game2Dir>\(.*\)<\/Game2Dir>.*/\1/p' "$SCRIPT_DIR/Game2Dir.local.props" | head -n 1)"
fi
if [[ -n "$GAME2_DIR" && -f "$GAME2_DIR/Game2.Simulation.dll" ]]; then
    BUILT_FOR="$(python3 - "$GAME2_DIR/Game2.Simulation.dll" <<'PY'
import re, sys
data = open(sys.argv[1], "rb").read()
m = re.search(b'F\x00i\x00l\x00e\x00V\x00e\x00r\x00s\x00i\x00o\x00n\x00\x00\x00(?:\x00\x00)?((?:[^\x00]\x00)+)', data)
if m:
    print(m.group(1).decode("utf-16le", errors="ignore").strip("\x00"))
PY
)"
    if [[ -n "$BUILT_FOR" ]]; then
        printf '%s\n' "$BUILT_FOR" > "$STAGE/built-for.txt"
    fi
fi

ZIP="$DIST/${NAME}_v${VERSION}.zip"
rm -f "$ZIP"
python3 - "$STAGE" "$ZIP" <<'PY'
import os, sys, zipfile
stage, out_zip = sys.argv[1], sys.argv[2]
with zipfile.ZipFile(out_zip, "w", compression=zipfile.ZIP_DEFLATED) as zf:
    for root, _, files in os.walk(stage):
        for fn in sorted(files):
            full = os.path.join(root, fn)
            rel = os.path.relpath(full, stage).replace("\\", "/")
            zf.write(full, rel)
PY

rm -rf "$STAGE"
echo "Package created: $ZIP"
