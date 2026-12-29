![Magenta Bridge for WingFlex DAP500](docs/hero-og.png)

# Magenta Bridge for WingFlex DAP500

A tiny, silent Windows system-tray bridge that unlocks the **WingFlex DAP 500** (`VID 0xC687`, `PID 0xB216`) as a universal autopilot panel across *any* aircraft in **Microsoft Flight Simulator 2024** (and MSFS 2020) — complete with live 12-LED mode annunciator sync and rock-solid backlighting.

No WingFlexApp3 / Wings-Bridge required. No MobiFlight required. No main window to clutter your desktop.

[Download the latest release](https://github.com/flyingsotong/magenta-bridge-dap500/releases/latest) · [Source](https://github.com/flyingsotong/magenta-bridge-dap500) · [Tip jar](https://magentadebrief.com/donate/)

---

## Features

- **Live 12-LED Autopilot Sync** — drives all 12 hardware mode LEDs (`AP`, `FD`, `HDG`, `TRK`, `NAV`, `APR`, `ALT`, `VS`, `VNAV`, `IAS`, `YD`, `LVL`) directly from MSFS SimConnect via HID Feature Report `0x02`, updating instantaneously whenever an AP mode changes.
- **Rock-Solid Backlighting + Keep-Alive** — includes a 2-second Feature Report `0x02` keep-alive heartbeat that defeats the DAP 500 firmware's 10-second sleep timer. Defaults to **Always On — High (75%)**, with `Max 100% / High 75% / Medium 50% / Low 25% / Auto (Follow Avionics) / Off` options saved across restarts, plus a **Lamp Test** in the tray menu.
- **Smart Pitch Wheel (`NOSE UP` / `NOSE DN`)** — behaves like a real GFC 500 pitch wheel across every aircraft:
  - In **VS mode** → adjusts vertical speed (`AP_VS_VAR_INC` / `AP_VS_VAR_DEC`)
  - In **IAS / FLC mode** → adjusts target airspeed (`AP_SPD_VAR_DEC` / `AP_SPD_VAR_INC`)
  - In **Pitch mode** → adjusts pitch reference (`AP_PITCH_REF_INC_UP` / `AP_PITCH_REF_INC_DN`)
- **Single-Knob `100 ft ↔ 1000 ft` ALT Step + Sync** — short-press the `ALT` knob to toggle `100 ft` / `1000 ft` increments (with a zero-focus dark/magenta HUD pill); long-press the `ALT` knob (~0.7 s) to sync AP altitude to your current altitude; press the `HDG` knob to sync the heading bug to live magnetic heading.
- **Silent System-Tray App** — lives in the notification area with a status icon (bright magenta when both DAP 500 and MSFS are connected, dim magenta when waiting for MSFS, grey when disconnected).
- **Direct Shared USB HID** — reads all 20 inputs (12 AP keys, HDG/ALT encoders + push switches, and pitch wheel) over shared HID (`FILE_SHARE_READ | FILE_SHARE_WRITE`).
- **Automatic Aircraft Detection & Hot-Reloadable JSON Profiles** — polls `TITLE` and `ATC MODEL` over SimConnect, switches profiles automatically, and reloads edits to `profiles/*.json` immediately while you fly.
- **Shared 15 KB WASM Gauge Module** — embeds the exact same `MagentaBridgeModule.wasm` (`magenta.bridge` CommBus channel) used by **Magenta Bridge for Octavi IFR-1** and **Magenta Bridge for MOZA MGX1000** with zero conflict. Full C++ source is in [`wasm/MagentaBridgeModule.cpp`](wasm/MagentaBridgeModule.cpp).

![Magenta Bridge for WingFlex DAP500 System Tray and HUD Pill](docs/tray-preview.png)

---

## Quick Start

1. **Close WingFlexApp3 / Wings-Bridge** (or disable the DAP 500 in it) so it doesn't double-fire inputs or fight over the LEDs, and leave `WINGFLEX DAP500` unbound in MSFS's own Controls menu.
2. **Download & run:** Unzip the latest release and launch **`MagentaBridge-DAP500.exe`**. *(Windows SmartScreen may show a prompt because the binary is unsigned — click **More info → Run anyway**.)*
3. **Install the WASM gauge module (optional, recommended for G1000 VNAV):**
   - Right-click the magenta tray icon → **WASM Gauge Module → Install WASM Module**.
   - If you already installed it via Magenta Bridge for Octavi IFR-1 or MGX1000, it will already show **Installed**.
   - Restart MSFS once after installing the WASM module. *(All standard SimConnect `K:` autopilot events and live 12-LED sync work even without the WASM module.)*

Optional: Right-click the tray icon → **Start with Windows** to run quietly on login.

---

## Included Profiles

Profiles live in `profiles/` beside the executable and inherit from `00-universal.json`:

| File | Profile | Auto-Matches | Highlights |
|---|---|---|---|
| `00-universal.json` | **Universal Default** | Fallback for any aircraft | Full 12-button GFC 500 AP, smart pitch wheel (VS / IAS-FLC / Pitch), HDG sync, 100/1000 ft ALT step toggle + long-press ALT sync. |
| `10-g1000-gfc500.json` | **G1000 NXi / GFC 500** | C172 G1000, DA40/DA62, Bonanza G36, Baron G58, Caravan, Kodiak, SR22 | Inherits universal AP; maps `VNAV` to `H:AS1000_VNAV_TOGGLE` with `K:GPS_VNAV_BUTTON` fallback. |
| `20-g3x-touch.json` | **G3X Touch** | JMB VL-3, Aeroprakt Vixxen, Pipistrel Virus, XCub, NXCub, Shock Ultra | Inherits universal AP, smart pitch wheel, HDG/ALT sync, and 100/1000 ft ALT step. |
| `30-airliner.json` | **Airliners & Business Jets** | A320/A330/A350, B737/747/777/787, CJ4, Longitude, TBM, Vision Jet, PC-12/24 | Maps `TRK` to Localizer Hold (`K:AP_LOC_HOLD`) and inherits universal AP controls. |

---

## Writing or Editing Profiles

Each profile is a plain JSON file in `profiles/`. Saving any file hot-reloads immediately.

```json
{
  "id": "my-plane",
  "name": "My Aircraft",
  "extends": "universal",
  "priority": 40,
  "match": ["MyAircraftName"],
  "bindings": {
    "VNAV": "H:AS1000_VNAV_TOGGLE|K:GPS_VNAV_BUTTON",
    "ALT_DEC": "K:AP_ALT_VAR_DEC:{ALT_STEP}",
    "ALT_INC": "K:AP_ALT_VAR_INC:{ALT_STEP}",
    "HDG_PUSH": "INTERNAL:SYNC_HDG"
  },
  "longPress": {
    "ALT_PUSH": "INTERNAL:SYNC_ALT"
  }
}
```

### Action Syntax

- **`K:<EVENT_NAME>`** or **`K:<EVENT_NAME>:<DATA>`** — Standard SimConnect event (e.g. `K:AP_MASTER`, `K:AP_ALT_VAR_INC:1000`, `K:TOGGLE_FLIGHT_DIRECTOR:1`).
- **`H:<GAUGE_EVENT>`** — HTML gauge event sent via `MagentaBridgeModule.wasm` over CommBus channel `magenta.bridge`.
- **`INTERNAL:<COMMAND>`** — Built-in bridge actions:
  - `INTERNAL:TOGGLE_ALT_STEP` — toggles ALT knob step between `100 ft` and `1000 ft`
  - `INTERNAL:SYNC_HDG` — syncs heading bug to live magnetic heading (`HEADING_BUG_SET`)
  - `INTERNAL:SYNC_ALT` — syncs AP altitude bug to live altitude (nearest 100 ft)
  - `INTERNAL:SMART_NOSE_UP` / `INTERNAL:SMART_NOSE_DOWN` — context-aware pitch wheel (VS / IAS-FLC / Pitch)
- **Sequences (`;`) & Fallbacks (`|`)** — Run multiple events with `;` or fallback chains with `|` (first supported fires).
- **Placeholders:** `{ALT_STEP}` (`100` or `1000`).

### DAP 500 Control Names (20 Inputs)

| Group | Control Names |
|---|---|
| **Autopilot Modes (12 LEDs)** | `AP`, `FD`, `HDG`, `TRK`, `NAV`, `APR`, `ALT`, `VS`, `VNAV`, `IAS`, `YD`, `LVL` |
| **HDG Knob** | `HDG_DEC`, `HDG_INC`, `HDG_PUSH` |
| **ALT Knob** | `ALT_DEC`, `ALT_INC`, `ALT_PUSH` |
| **Pitch Wheel** | `NOSE_UP`, `NOSE_DOWN` |

---

## Troubleshooting & Diagnostics

- **Open Log File** from the tray menu (`%LOCALAPPDATA%\MagentaBridge\DAP500\bridge.log`) to see detected aircraft titles, active profile, and SimConnect status.
- Toggle **Log Button Presses (Debug)** in the tray menu to trace every physical press and dispatched action in real time.
- CLI diagnostics:
  - `MagentaBridge-DAP500.exe --probe --seconds 15` — print every physical button/encoder press.
  - `MagentaBridge-DAP500.exe --test-leds` — flash all 12 LEDs and backlight to verify hardware write access.

---

## Building from Source

Requires the **.NET 8 SDK** on Windows:

```powershell
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o dist/MagentaBridge-DAP500
```

---

## Feedback & Contact

Have feedback, a bug report, or a profile request for another aircraft? Open an [issue on GitHub](https://github.com/flyingsotong/magenta-bridge-dap500/issues) or email me directly at **alan@magentadebrief.com**.

---

## License

MIT — see [LICENSE](LICENSE).
