# SE2WheelControls

A Space Engineers 2 plugin that brings classic **Space Engineers 1–style wheel suspension controls** into Space Engineers 2 — both in the **Terminal Control Panel (`K`)** and directly in the **Build Vision** HUD.

## Features

When you select one or more Wheel Suspension blocks (single wheel, multi-select, or block group) in the Terminal Control Panel (`K`), the stock SE2 wheel sliders (`Damping`, `Stiffness`, `Acceleration`) are replaced by a clean **WHEEL SETTINGS** panel with all Space Engineers 1 controls:

- **Steering (`ON` / `OFF`)** — Toggle steering per wheel. Front wheels default to `ON` and rear wheels default to `OFF` (matching vanilla SE2). Turning Steering `OFF` immediately centers the wheel.
- **Invert Steering (`ON` / `OFF`)** — Reverse steering direction per wheel. Front wheels default to `OFF` and rear wheels default to `ON`, so enabling Steering on rear wheels immediately gives classic 4-wheel counter-steering (turn `Invert Steering` `OFF` on rear wheels for crab steering).
- **Power (`0% – 100%`)** — Controls wheel acceleration power (`TangentialAccelerationRate` up to `2.0× MaxAccelerationRate`, i.e., up to `20×` stronger than vanilla's `1 m/s²` default) while preserving SE2's mass-scaled hill-climb torque and smooth traction control. Setting `0%` fully disengages the wheel's throttle & motor so unpowered axles roll freely without dragging down powered axles (while keeping brakes active).
- **Height Offset (`meters`)** — Live suspension ride-height offset using Space Engineers 1's sign convention: **negative values push the wheel downward (raising the vehicle chassis)**, **positive values retract the wheel upward (lowering the chassis)**. Range adapts automatically to each wheel size's suspension travel.
- **Strength (`0% – 100%`)** — Suspension spring strength, kept in sync with Space Engineers 2's `SuspensionStiffness`.
- **Max Steer Angle (`0° – 60°`)** — Per-wheel maximum steering angle, overriding the stock 20° definition limit and adjusting steering speed accordingly.
- **Propulsion Override (`-100% – +100%`)** — Continuously drives the wheel forward (`+`) or backward (`-`) at proportional speed even without holding `W`/`S` or sitting in a cockpit (automatically paused while the parking brake `P` is engaged). Includes a quick `0` reset button.
- **Automatic Per-World & Per-Grid Persistence** — All 7 wheel settings are automatically saved per world and per grid to `%APPDATA%\SpaceEngineers2\WheelControls\Worlds\` (or `~/.config/SpaceEngineers2/WheelControls/Worlds/` on native Linux) and restored automatically on world reload, streaming, or Save As — without modifying your vanilla SE2 save files.

## Build Vision Compatibility

**SE2WheelControls is fully compatible with the [Build Vision](https://se2pl.dev) plugin!**

- **Zero setup required**: If Build Vision is installed, `SE2WheelControls` automatically detects it and replaces the stock wheel rows (`Damping`, `Stiffness`, `Acceleration`) inside the Build Vision HUD with all 7 SE1 wheel settings alongside `Enabled` and `Show On HUD`.
- **Full Build Vision controls**: Supports Peek (`Ctrl`), Open (`Ctrl + Scroll`), `LMB` (toggle / confirm), `RMB` (cancel & revert / close), and precision scroll multipliers (`Ctrl` `0.1×`, `Shift` `5×`, `Ctrl+Shift` `10×`).
- **Live two-way sync**: Changes made through Build Vision and the Terminal Control Panel (`K`) share the exact same server state and stay in sync immediately.
- **Completely optional**: If Build Vision is not installed, the Build Vision integration cleanly disables itself with zero errors or side effects.

## Installation & Usage

### Option 1: SE2PluginLoader (Linux & Windows)
1. Download the release zip from [Releases](../../releases) and extract it to a folder.
2. Add `SE2WheelControls.dll` as a manual plugin in **SE2PluginLoader** (keep `0Harmony.dll` next to it).
3. Launch Space Engineers 2.

### Option 2: Standalone (Windows)
1. Download the release zip from [Releases](../../releases) and extract it to a folder.
2. Double-click **`launch.cmd`** — it locates your Steam install of Space Engineers 2, checks the game build against `built-for.txt`, and launches the game with the plugin loaded.

### Option 3: Steam Launch Options
Extract the release zip and set Space Engineers 2's Steam Launch Options to:
```text
"-plugins:C:\path\to\SE2WheelControls.dll"
```

### In-Game Usage
1. Load a single-player world with a wheeled vehicle.
2. **Terminal (`K`)**: Select any Wheel Suspension block (or multi-select / group of wheels) in the Control Panel to adjust all settings under **WHEEL SETTINGS**.
3. **Build Vision** (if installed): Aim at any Wheel Suspension and press `Ctrl` (Peek) or `Ctrl + Scroll` (Open).

## Keys

None — all controls live in the Terminal Control Panel (`K`) and optionally inside Build Vision.

## Building from Source

Requires **.NET 9 SDK** and a retail Steam installation of **Space Engineers 2**.

- **Windows**: `dotnet build SE2WheelControls.csproj -c Release` (automatically locates Steam and writes git-ignored `Game2Dir.local.props`), or package a release zip with `.\package.ps1 -Version 0.3.0`.
- **Linux**: Create `Game2Dir.local.props` (or set `SE2_GAME_DIR` to your `SpaceEngineers2/Game2` directory), then run `./run-game.sh --no-launch` to build or `./package.sh 0.3.0` to package a release zip.

## Known Limitations

- Single-player / host only (wheel physics run on the in-process server).
- Settings are stored locally in per-world JSON files alongside the plugin data folder (not embedded inside blueprints or world saves).
- Built and tested against Space Engineers 2 **`4.1.1.97`**.

## Before You Run It

A Space Engineers 2 plugin is native .NET code that runs inside the game process with full access to your PC. **Only run plugins you built yourself or received from someone you trust.**

## License & Third-Party Notices

Licensed under the [MIT License](LICENSE).

Uses [Harmony](https://github.com/pardeike/Harmony) (`0Harmony.dll`, MIT License — see `0Harmony-LICENSE.txt`).
