# FS Copilot — Base Architecture & Codebase Audit

This document captures the baseline architecture of FS Copilot as found in this repository, along with specific synchronization defects and constraints identified prior to implementing State Sync enhancements.

## 1. High-Level System Architecture

FS Copilot consists of four cooperating components:

```
┌─────────────────────────────────────────────────────────────────────────┐
│                    FsCopilot (.NET 9 / Avalonia App)                    │
│                                                                         │
│  MainViewModel ──▶ Definitions (YAML + Jint JS expressions)             │
│        │                 │                                              │
│        ▼                 ▼                                              │
│   MasterSwitch ──▶ Coordinator ◀──────────▶ HybridNetwork               │
│        │                 │                   ├─ P2PNetwork (LiteNetLib) │
│        ▼                 ▼                   └─ RelayNetwork (Fallback) │
│              SimClient (1 Producer + 3 Consumers)                       │
└──────────────────────────┬──────────────────────────────────────────────┘
                           │ SimConnect (SimVars, K-Events, Client Data)
                           ▼
┌─────────────────────────────────────────────────────────────────────────┐
│             FsCopilot.Bridge.Wasm (In-Sim Standalone WASM)              │
│                                                                         │
│  • Slave freeze/unfreeze (Lat/Lon/Alt/Attitude)                         │
│  • Frame-rate Physics & Surfaces interpolation (stream_buffer/time_shift)│
│  • var_watcher polling for non-SimConnect vars (B:, Z:, etc.)           │
│  • RPN execution (FSC_EXE -> execute_calculator_code)                   │
│  • CommBus bridge (FSC_GAUGE_EVENT <-> FSC_BUS_OUT / FSC_BUS_IN)        │
└──────────────────────────┬──────────────────────────────────────────────┘
                           │ MSFS CommBus (JS <-> WASM)
                           ▼
┌─────────────────────────────────────────────────────────────────────────┐
│             FsCopilot.Bridge (HTML_UI VFS Package Override)             │
│                                                                         │
│  • Overrides HTML_UI/Pages/VCockpit/Core/VCockpit.js (PANEL_PATCH)      │
│  • Wraps EventTarget.prototype.addEventListener                         │
│  • Hook.js: intercepts instrument.onInteractionEvent -> H: events       │
│  • HtmlEvents (events.js): hashes DOM paths & replays mouseup/input/key │
└─────────────────────────────────────────────────────────────────────────┘
```

A fourth project, `FsCopilot.Discovery`, provides STUN hole-punching signaling (UDP port 3480), relay fallback (UDP port 3600), and WebSocket stats.

## 2. Core Data Flows

### 2.1 Control Ownership (`MasterSwitch`)
- `MasterSwitch` tracks a `BehaviorSubject<bool> _master` (default `true`; calling `Join()` flips to `false`).
- Sends `BehaviorControl.Master (1)` or `BehaviorControl.Slave (2)` every 200 ms to WASM via `FSC_CONTROL`.
- In WASM (`apply_control`), Slave mode engages SimConnect freezes (`FREEZE_LATITUDE_LONGITUDE_SET`, `FREEZE_ALTITUDE_SET`, `FREEZE_ATTITUDE_SET`) and sets `L:FSC_CONTROL`. If the desktop app stops heartbeating for >1 s, WASM automatically unfreezes the aircraft and clears watched variables.
- Any peer can claim control via UI ("Take Control") or `K:TOGGLE_LAUNCH_BAR_SWITCH`, broadcasting a `SetMaster(PeerId)` packet.

### 2.2 Flight Physics & Control Surfaces
- `Physics` (lat/lon/alt/pitch/bank/hdg/VS/G/velocities) and `Surfaces` (aileron/elevator/rudder 16k) are sampled at **20 Hz** (50 ms) on Master and sent via **unreliable sequenced UDP**.
- Slave pushes them to WASM (`FSC_PHYSICS`, `FSC_SURFACES`), where `time_shift` aligns sender clocks and `stream_buffer` interpolates at `now - k_delay_sec` each frame.

### 2.3 Aircraft Systems & Cockpit Variables (`Definitions` + `Coordinator`)
Aircraft profiles are YAML files supporting `include:`, `master:`, `shared:`, and `ignore:`:

| Section | Direction | Transport | Sampling | Local Write Path |
|---|---|---|---|---|
| `master:` | Master → Slave only | Unreliable (Sequenced) | 33 Hz (30 ms) | `SimClient.Set` (SimConnect `SetDataOnSimObject` / `TransmitClientEvent_EX1` / RPN fallback) |
| `shared:` | Bidirectional | Reliable Ordered | Event/change driven (`H:` delayed 500 ms) | `SimClient.Execute` (WASM `execute_calculator_code`), or `SimClient.Set` if expression contains `>K:#` |
| `ignore:` | N/A | N/A | N/A | Suppresses `Interact` DOM events for named HTML instruments |

Supported variable prefixes in `SimClient.Stream`:
- `A:` — Standard SimConnect SimVar (`SIMCONNECT_PERIOD.SIM_FRAME`, `SIMCONNECT_DATA_REQUEST_FLAG.CHANGED`).
- `L:` — Local variable via SimConnect (`SIMCONNECT_DATATYPE.FLOAT32`).
- `K:` — SimConnect client event subscription (`MapClientEventToSimEvent`).
- `H:` — Intercepted in JS (`hook.js` → `CommBus` → `FSC_BUS_OUT`).
- `B:`, `Z:`, and others (`X:name`) — Polled in WASM `var_watcher` via `execute_calculator_code("(name, units)")` with epsilon `1e-6`, sent via `FSC_VARIABLE`.

### 2.4 Network Packet Schema Enforcement (`Codecs`)
- Both `P2PNetwork` and `RelayNetwork` compute `Codecs.Schema` by hashing every registered packet type's assembly-qualified name and contract properties/fields **in registration order**.
- Peers with mismatched schemas are rejected (`ConnectionResult.Rejected` → *"Both sides must use the same FS Copilot version"*).
- **Important**: Any new packet registered on `INetwork` automatically updates `Codecs.Schema`, ensuring both peers must run a compatible version and preventing silent binary framing errors.

## 3. Baseline Audit Findings & Bugs Discovered

During code inspection, the following defects and architectural limitations were found:

1. **WASM `FSC_EXE` Client Data Size Mismatch (Bug)**
   - In `FsCopilot.Bridge.Wasm/wasm_module.cpp` (`module_init`), `def_exe` (`FSC_EXE`) was created with `sizeof(fsc::protocol::var_set)` (200 bytes), whereas `SimClient.cs` registers and writes `StrMsg` (512 bytes) and `dispatch()` casts `def_exe` to `fsc::protocol::str_msg`.
   - **Impact**: Long RPN expressions or SimConnect buffer copies mismatch the client data definition size. Must use `sizeof(fsc::protocol::str_msg)`.

2. **No Initial State Sync on Peer Join**
   - `Coordinator` subscribes to SimConnect `CHANGED` streams when the aircraft loads. When a Slave connects mid-flight or after preflight setup, Master never pushes its current state table.

3. **Missing Pre-Apply State Check (Only a Narrow `TOGGLE` Hack)**
   - `Coordinator.cs` only checks `update.Value.Equals(currentValue)` if the generated RPN expression contains `(>K:` or `>B:)` **and** `"TOGGLE"`.
   - For all other `shared` definitions, receiving a value that already matches local state still calls `Skip.Next(getVar)` and executes the RPN command. If the sim produces no change event, `Skip` stays armed for 2 seconds and either swallows the next real pilot action or logs a false desync warning.
   - Furthermore, `.Equals()` fails across numeric CLR types (`float` vs `double` vs `int`) and tiny floating-point jitter.

4. **Count-Based Echo Suppression (`Skip.cs`) Is Fragile**
   - `Skip` only counts occurrences by variable name with a fixed 2 s TTL.
   - Fails if: (a) a remote write is a no-op (counter hangs), (b) an animated knob emits intermediate values (only 1st tick skipped, 2nd echoes back and ping-pongs), or (c) the user deliberately changes the same switch within 2 s.

5. **Open-Loop Execution (No Verification / Convergence)**
   - Once a remote update is applied, FS Copilot never verifies whether the local sim actually reached the target value. Stepped/rotary knobs, guarded switches, or dropped sim events stay permanently desynced.

6. **No Periodic State Reconciliation (Anti-Entropy)**
   - Unreliable `master:` packets or missed/conflicting `shared:` transitions are never detected or healed after the fact.

7. **Input-Only HTML/Avionics Sync (`events.js`)**
   - `HtmlEvents` hashes DOM elements purely by sibling-index paths (`TAG:idx/...`) and replays raw mouse/keyboard events without verifying page context or element state.
