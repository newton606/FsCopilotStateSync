# GSX Pro Synchronization Research (Phase 2 Design)

## 1. Feasibility Summary

Syncing **FSDreamTeam GSX Pro** from **Host (Master) → Slave** when both pilots have GSX installed is **feasible**, provided we sync **high-level service triggers, menu selections, and state guards** rather than blindly mirroring all `L:FSDT_GSX_*` LVars.

A commented-out catalog of ~130 GSX LVars already exists in [FSDT_GSX.yaml](../Definitions/modules/FSDT_GSX.yaml). This document classifies those LVars and outlines the safe architecture for Phase 2.

---

## 2. Automatic Presence & Capability Detection

Before enabling any GSX sync traffic, both peers must verify GSX is active:

| LVar | Meaning |
|---|---|
| `L:FSDT_GSX_COUATL_STARTED` | `1` when Couatl scripting engine is running and connected to MSFS |
| `L:FSDT_GSX_VERSION_MAJOR` / `_MINOR` / `_BUILD` | Installed GSX version |
| `L:FSDT_GSX_MSFS2024` | Whether running under MSFS 2024 |

### Handshake Protocol
- Add a `PeerCapabilities` packet exchanged on connection (and whenever `L:FSDT_GSX_COUATL_STARTED` transitions `0 → 1`):
  - `HasGsx: bool`
  - `GsxVersion: string` (e.g., `major.minor.build`)
- **Rule**: GSX sync activates **only** when both Host and Slave report `HasGsx == true`.
- If only one peer has GSX, GSX sync remains dormant (and UI can display a subtle notice).

---

## 3. Classification of `L:FSDT_GSX_*` Variables

Blindly placing all LVars from `FSDT_GSX.yaml` under `shared:` or `master:` will break GSX because most variables are **Couatl telemetry outputs**, not writable inputs.

### Category A — Telemetry / Service State Machine (Read-Only Outputs from Couatl)
Typical GSX service state values:
- `1` = Service can be called (available)
- `2` = Service is not available
- `3` = Bypassed
- `4` = Service has been requested
- `5` = Service is currently being performed
- `6` = Service completed

Variables:
- `L:FSDT_GSX_BOARDING_STATE`, `L:FSDT_GSX_DEBOARDING_STATE`
- `L:FSDT_GSX_REFUELING_STATE`, `L:FSDT_GSX_FUELHOSE_CONNECTED`
- `L:FSDT_GSX_CATERING_STATE`, `L:FSDT_GSX_CLEANING_STATE`, `L:FSDT_GSX_WATER_STATE`, `L:FSDT_GSX_LAVATORY_STATE`
- `L:FSDT_GSX_DEPARTURE_STATE`, `L:FSDT_GSX_PUSHBACK_STATUS`, `L:FSDT_GSX_FOLLOWME_STATE`
- `L:FSDT_GSX_OPERATEJETWAYS_STATE`, `L:FSDT_GSX_OPERATESTAIRS_STATE`
- `L:FSDT_GSX_GPU_STATE`, `L:FSDT_GSX_GPU_CONNECTED`, `L:FSDT_GSX_JETWAY_POWER`, `L:FSDT_GSX_JETWAY_AIR`
- `L:FSDT_GSX_DEICE_STATE` / `L:FSDT_GSX_DEICING_STATE`
- `L:FSDT_GSX_NUMPASSENGERS_BOARDING`, `L:FSDT_GSX_BOARDING_CARGO_PERCENT`, etc.

**How to use Category A**:
- On **Host**: Observe transitions (e.g., `1 → 4` requested, or jetway/stairs/GPU state changes) to know *what* service the Host just initiated.
- On **Slave**: Read before triggering any action (state-check-before-trigger!) so Slave never double-triggers an already-active/completed service, and track convergence/health. **Never write directly to these expecting Couatl to spawn equipment.**

### Category B — Writable Couatl Control & Trigger LVars (Safe Inputs)
- `L:FSDT_GSX_MENU_OPEN` (`1` opens/reloads the GSX menu)
- `L:FSDT_GSX_MENU_CHOICE` (`0..9` chooses menu item 1..10; resets to `-1` after Couatl consumes it)
- `L:FSDT_GSX_SetGate_Name`, `L:FSDT_GSX_SetGate_Number`, `L:FSDT_GSX_SetGate_Suffix` (gate selection)
- `L:FSDT_GSX_ENGINE_START_CONFIRMED` (confirming good engine start during pushback)
- `L:FSDT_GSX_BYPASS_PIN` (bypass pin status)
- `L:FSDT_GSX_NUMPASSENGERS_TOTAL`, `L:FSDT_GSX_NUMCREW`, `L:FSDT_GSX_NUMPILOTS`
- `L:FSDT_GSX_START_BEFORE_PUSH`
- `L:FSDT_GSX_DEICING_TYPE`, `L:FSDT_GSX_DEICING_CONCENTRATION`
- `L:FSDT_GSX_SET_REMOTECONTROL`

### Category C — Conflict-Prone / Dangerous Variables (DO NOT Blindly Sync!)
- **`L:FSDT_VAR_Frozen`**, **`L:FSDT_GSX_PUSHBACK_STEER`**, **`L:FSDT_GSX_PUSHBACK_STEER_MSFS`**, **`L:FSDT_GSX_PUSHBACK_HEADING`**, **`L:FSDT_GSX_SETTINGS_PUSHBACK_FULLFREEZE`**:
  - FS Copilot's WASM module already freezes the Slave aircraft and streams `Physics` from Master at 20 Hz. If Slave's Couatl also freezes/moves the Slave aircraft during pushback, both freeze controllers will fight each other!
- **`L:FSDT_GSX_AUTOMATION_FUEL`**, **`L:FSDT_GSX_AUTOMATION_PAYLOAD`**, **`L:FSDT_GSX_AUTOMATION_DOORS`**, **`L:FSDT_GSX_AIRCRAFT_EXIT_*_TOGGLE`**, **`L:FSDT_GSX_AIRCRAFT_CARGO_*_TOGGLE`**:
  - If Slave's GSX independently modifies fuel, payload, and doors while Host's FS Copilot syncs those exact aircraft variables, they will oscillate and fight.

---

## 4. Recommended Host → Slave GSX Sync Architecture

### 4.1 Dual-Strategy Triggering
1. **Menu-Label-Verified Replay (Best for submenus: pushback direction, operator choice, gate choice, de-ice fluid)**
   - Hook the GSX in-sim toolbar panel (Coherent HTML) or capture `L:FSDT_GSX_MENU_CHOICE` alongside the current menu title and item text.
   - Send `GsxMenuAction(MenuTitle, ItemText, ChoiceIndex, Timestamp)` from Host → Slave.
   - On Slave: open GSX menu (`1 (>L:FSDT_GSX_MENU_OPEN)`), wait for menu population, match by `ItemText` (falling back to `ChoiceIndex` if menu title matches), and write `idx (>L:FSDT_GSX_MENU_CHOICE)`.
   - Matching by **label text** prevents picking the wrong menu item if the two pilots have slightly different airport/operator lists.

2. **Service State Reconciliation (For top-level services triggered via EFB/aircraft integration like Fenix/PMDG/FBW)**
   - Many modern aircraft (Fenix A320, PMDG 777/737, iniBuilds) trigger GSX internally via Couatl remote control without the pilot opening the GSX toolbar menu!
   - By watching Host's Category A state transitions (`BOARDING_STATE: 1→4`, `REFUELING_STATE: 1→4`, `CATERING_STATE: 1→4`, `OPERATEJETWAYS_STATE`, `OPERATESTAIRS_STATE`, `GPU_STATE`, `DEICING_STATE`, `DEBOARDING_STATE`), Host detects GSX actions even when initiated from an aircraft EFB!
   - Host emits `GsxServiceCommand(ServiceType, TargetAction)` → Slave checks its own `L:FSDT_GSX_*_STATE` first; if not already active/requested, Slave invokes the corresponding GSX menu item via `L:FSDT_GSX_MENU_OPEN` + `L:FSDT_GSX_MENU_CHOICE` (or remote control API).

### 4.2 Slave Conflict Prevention Policy
When running as **Slave** with GSX sync enabled:
- **Fuel / Payload / Doors**: Master's aircraft profile remains the single source of truth. Slave should disable local GSX fuel/payload/door automation where possible (`L:FSDT_GSX_SETTINGS_PROGRESS_REFUEL = 0`, `L:FSDT_GSX_AUTOMATION_FUEL = 0`, `L:FSDT_GSX_AUTOMATION_PAYLOAD = 0`, `L:FSDT_GSX_AUTOMATION_DOORS = 0`) so Couatl renders the visual trucks/passengers/stairs/jetway without fighting Master's aircraft state.
- **Pushback Mode (Configurable Option)**:
  - *Safe Default*: Suppress Couatl pushback aircraft movement on Slave (Master's `Physics` stream already smoothly pushes the Slave aircraft back along the exact path).
  - *Experimental Visual Tug*: Optionally test triggering GSX pushback on Slave with `L:FSDT_GSX_SETTINGS_PUSHBACK_FULLFREEZE = 0` and WASM freeze priority, to verify whether Couatl's tug follows without fighting `apply_physics`.

### 4.3 Known Limitations
- Local Couatl animations (individual passenger walking paths, vehicle speeds) are autonomous per client — expect ~1–2 second visual alignment, not frame-exact lockstep.
- Both pilots should use matching scenery/GSX airport profiles for identical gate geometry and jetway placement.
- Late-joining mid-boarding will sync aircraft fuel/payload/doors immediately via Phase 1's state snapshot, while GSX visual vehicles can only start fresh or wait for the next service phase.

---

## 5. Phase 2 Implementation Notes

Implemented in `FsCopilot/Simulation/Gsx/GsxModels.cs` and `FsCopilot/Simulation/Gsx/GsxSyncService.cs`, wired into `Program.cs`, `MainViewModel.cs`, and `MainWindow.axaml`:

1. **Capability Handshake (`GsxCapabilities` packet) & Version Mismatch Gate**:
   - Monitors `L:FSDT_GSX_COUATL_STARTED` and `L:FSDT_GSX_VERSION_MAJOR/MINOR/BUILD`.
   - Exchanges capabilities on peer join and whenever local Couatl state changes.
   - Activates GSX sync **strictly** when both local and at least one connected peer report `HasGsx == true`.
   - **Version Mismatch Safety Gate**: If both peers have GSX but their versions differ, GSX sync pauses (`RequiresVersionApproval = true`) and displays an amber warning banner showing both versions with **Recheck** and **Accept Anyway** buttons so pilots can inspect and explicitly accept potential menu/profile differences before enabling GSX sync. Acceptance resets automatically if peers disconnect or versions change.
2. **Host → Slave Service & Menu Orchestration**:
   - Watches all 13 `L:FSDT_GSX_*_STATE` LVars on Host; genuine transitions into `Requested (4)` or `Performing (5)` emit `GsxServiceCommand` (handles both menu-triggered and EFB-triggered GSX calls, e.g. Fenix/PMDG/iniBuilds).
   - Watches `L:FSDT_GSX_MENU_CHOICE` (`0..9`) on Host to forward submenu choices (`GsxMenuChoicePacket`), with a `MenuToServiceCorrelationWindow` (1.5 s) so a single menu click does not emit duplicate commands.
   - On Slave, all menu triggers run through a **serialized command queue** (`1 (>L:FSDT_GSX_MENU_OPEN)` → `MenuOpenDelay` → `slot (>L:FSDT_GSX_MENU_CHOICE)` → `CommandSpacing`) and always perform a **pre-trigger state check** against Slave's own `L:FSDT_GSX_*_STATE` to prevent double-triggering.
   - **Smart Submenu Check (`L:FSDT_GSX_MENU_OPEN`)**: For menu-choice replays (submenus like operator, gate, or de-ice fluid selection), Slave checks `L:FSDT_GSX_MENU_OPEN` first; if the submenu is already open (`== 1`), Slave sends `choice (>L:FSDT_GSX_MENU_CHOICE)` directly without re-writing `MENU_OPEN=1` (which would close or reset the submenu).
   - Syncs safe Category B writable LVars (`SetGate_*`, `NUMPASSENGERS_TOTAL`, `ENGINE_START_CONFIRMED`, `BYPASS_PIN`, `DEICING_TYPE`, etc.) one-way Host → Slave with pre-apply checks and an initial snapshot upon GSX activation.
3. **Full GSX State Reconciliation & Pushback Sync (`GsxStateSnapshotPacket`)**:
   - Host broadcasts a full live GSX state snapshot (all 13 service states + `L:FSDT_GSX_JETWAY`, `L:FSDT_GSX_STAIRS`, `L:FSDT_GSX_GPU_CONNECTED`, `L:FSDT_GSX_FUELHOSE_CONNECTED`, `L:FSDT_GSX_PUSHBACK_STATUS`) on join, on change (300 ms debounce), and periodically every 5 s.
   - Slave reconciles against its live local GSX state: automatically catches up active services/equipment on late join, syncs ground equipment **disconnects** (Jetways / Stairs / GPU transitioning back to `Callable`), and reports live state convergence in the UI.
   - **Pushback Sync (`AllowSlavePushback = true` by default)**: Syncs GSX pushback triggers, direction submenus, bypass pin, and engine-start confirmation to Slave while keeping `L:FSDT_GSX_SETTINGS_PUSHBACK_FULLFREEZE = 0` on Slave so Couatl renders the tug/crew without fighting Master's `Physics` stream.
4. **GSX Airport Profile Check & Safe `.ini` Sync (`GsxProfileSyncService`)**:
   - Scans `%APPDATA%\virtuali\GSX\MSFS\` for departure & arrival airport profiles (`{ICAO}-*.ini` and companion `.py`) whenever a SimBrief OFP is synced and compares SHA-256 hashes between Host and Slave.
   - When `.ini` profiles differ, Slave gets a one-click **Sync from Host** button that backs up any conflicting local `{ICAO}*.ini` into `_FsCopilot_Backup\`, transfers Host's `.ini` in 16 KB SHA-256-verified chunks, and alerts if companion `.py` scripts differ (Python scripts are never auto-copied/executed for security).
5. **Slave Conflict Guards (Automatic Apply & Restore)**:
   - On entering active Slave GSX mode, saves and disables Slave's `AUTOMATION_FUEL`, `AUTOMATION_PAYLOAD`, `AUTOMATION_DOORS`, `SETTINGS_PROGRESS_REFUEL`, and `SETTINGS_PUSHBACK_FULLFREEZE`.
   - Automatically restores Slave's saved GSX automation LVars on disconnect, role handover (`TakeControl`), or disposal.
6. **UI Visibility (`MainViewModel` / `MainWindow`)**:
   - Displays live `StateSyncText` + a Slave **Resync** button, `GsxStatusText` (including live state reconciliation status), `GsxProfileStatusText`, and amber review banners for GSX version or airport profile mismatches.

