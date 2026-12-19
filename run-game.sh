#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DEPLOY_DIR="$SCRIPT_DIR/bin/Deploy"
STAGE_DIR="${XDG_DATA_HOME:-$HOME/.local/share}/SE2WheelControls/Deploy"

GAME2_DIR="${SE2_GAME_DIR:-}"
if [[ -z "$GAME2_DIR" && -f "$SCRIPT_DIR/Game2Dir.local.props" ]]; then
    GAME2_DIR="$(sed -n 's/.*<Game2Dir>\(.*\)<\/Game2Dir>.*/\1/p' "$SCRIPT_DIR/Game2Dir.local.props" | head -n 1)"
fi
if [[ -z "$GAME2_DIR" || ! -f "$GAME2_DIR/Game2.Simulation.dll" ]]; then
    echo "Space Engineers 2 Game2 directory not found."
    echo "Set SE2_GAME_DIR or create Game2Dir.local.props pointing to your SpaceEngineers2/Game2 folder."
    exit 1
fi

STEAMAPPS_DIR="$(dirname "$(dirname "$(dirname "$GAME2_DIR")")")"
COMPAT_DATA="$STEAMAPPS_DIR/compatdata/1133870"

echo "Building SE2WheelControls (Release)..."
dotnet build "$SCRIPT_DIR/SE2WheelControls.csproj" -c Release

mkdir -p "$DEPLOY_DIR" "$STAGE_DIR"
cp "$SCRIPT_DIR/bin/Release/SE2WheelControls.dll" "$SCRIPT_DIR/bin/Release/0Harmony.dll" "$DEPLOY_DIR/"
cp "$SCRIPT_DIR/bin/Release/SE2WheelControls.dll" "$SCRIPT_DIR/bin/Release/0Harmony.dll" "$STAGE_DIR/"

WIN_PLUGIN_PATH="Z:$(echo "$STAGE_DIR/SE2WheelControls.dll" | sed 's|/|\\|g')"
echo "Deployed to: $DEPLOY_DIR"
echo "Staged at:   $STAGE_DIR"
echo "Plugin arg:  \"-plugins:$WIN_PLUGIN_PATH\""

if [[ "${1:-}" == "--no-launch" ]]; then
    exit 0
fi

# Find Proton script
PROTON_SCRIPT=""
for candidate in \
    "$STEAMAPPS_DIR/common"/Proton*/proton \
    "$HOME/.local/share/Steam/steamapps/common"/Proton*/proton \
    "$HOME/.steam/steam/steamapps/common"/Proton*/proton \
    "$HOME/.local/share/Steam/compatibilitytools.d"/Proton*/proton; do
    if [[ -f "$candidate" ]]; then
        PROTON_SCRIPT="$candidate"
    fi
done

if [[ -n "$PROTON_SCRIPT" && -d "$COMPAT_DATA" ]]; then
    echo "Launching Space Engineers 2 via Proton: $PROTON_SCRIPT"
    STEAM_ROOT="$(dirname "$STEAMAPPS_DIR")"
    [[ -d "$HOME/.local/share/Steam" ]] && STEAM_ROOT="$HOME/.local/share/Steam"
    export STEAM_COMPAT_DATA_PATH="$COMPAT_DATA"
    export STEAM_COMPAT_CLIENT_INSTALL_PATH="$STEAM_ROOT"
    export SteamAppId=1133870
    export SteamGameId=1133870
    cd "$GAME2_DIR"
    exec python3 "$PROTON_SCRIPT" waitforexitandrun "$GAME2_DIR/SpaceEngineers2.exe" "-plugins:$WIN_PLUGIN_PATH"
elif command -v steam >/dev/null 2>&1; then
    echo "Launching Space Engineers 2 via Steam CLI..."
    exec steam -applaunch 1133870 "-plugins:$WIN_PLUGIN_PATH"
else
    echo "Could not find Proton or steam CLI. Start SE2 with Launch Options:"
    echo "  \"-plugins:$WIN_PLUGIN_PATH\""
    exit 1
fi
