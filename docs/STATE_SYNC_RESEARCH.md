# State Synchronization Research & Design Specification

## Goal

Move FS Copilot from **input/event forwarding** toward **authoritative, verified state synchronization** across:
1. Cockpit controls, switches, knobs, buttons, and analog/digital instruments.
2. Avionics & FMS state (both stock/Working Title JS avionics and third-party WASM aircraft).
3. Internal touchscreen checklists (e.g., **PMDG 777 Electronic Checklist / ECL** and EFB checklists).

---

## Phase 1: Core State Sync Engine (Aircraft Variables, Knobs, Buttons, Instruments)

### 1.1 Fundamental Design Shift: State-First + Closed-Loop Convergence

Every tracked definition in a YAML profile falls into one of two categories:
- **Stateful Variables** (`A:`, `L:`, `B:`, `Z:`, etc.): Have a readable, persistent state value (`currentValue`) in the simulator.
- **Stateless Impulse Events** (`H:`, `K:`): Represent instantaneous triggers with no readable value of their own.

For all **Stateful Variables**, synchronization should follow a 5-stage state-machine model:

```
Remote Update (target) ──▶ [1. Pre-Apply State Check]
                                │
                  already equal?├─ Yes ──▶ No-op (do NOT arm echo filter, do NOT execute)
                                │
                                ▼ No
                       [2. Value-Aware Echo Filter]
                          Record (name, expectedValue, ttl)
                                │
                                ▼
                       [3. Apply Expression / SimSet]
                                │
                                ▼
                       [4. Closed-Loop Verify (after settle delay)]
                                │
                  local == target? ── Yes ──▶ Converged!
                                │
                                ▼ No (retries remaining)
                       [5. Re-apply / Step toward target]
                          (e.g. re-run JS Set(target, current) which
                           computes next INC/DEC or toggle until converged)
```

### 1.2 Value Comparison & Tolerance (`StateValueComparer`)
SimConnect and WASM return heterogeneous CLR types (`float`, `double`, `int`, `uint`, `bool`, `string`, etc.):
- `L:` variables arrive as `float` (`FLOAT32`), while `var_watcher` returns `double` and `A:` Bool/Enum arrives as `int`.
- Comparing values with `object.Equals()` causes false mismatches between `1` (`int`), `1.0f` (`float`), `1.0d` (`double`), and `true` (`bool`).
- **Solution**: Canonical numeric normalization:
  - Convert numeric/boolean values to `double` (`bool` → `1.0`/`0.0`).
  - Compare with `Math.Abs(a - b) <= epsilon` (default `1e-4` for floats/doubles; exact for strings; configurable per YAML link via optional `eps:` / `tolerance:`).
  - Canonicalize values before hashing (quantized by tolerance) so Master and Slave compute identical state digests despite minor `float`/`double` representation differences.

### 1.3 Value-Aware Echo Suppression (`EchoSuppressor` replacing naive `Skip`)
Instead of a blind integer counter:
- When applying a remote value `target` to variable `name`, register an expected echo entry `(ExpectedValue, Tolerance, ExpiresAtUtc, RemainingCount)`.
- When the local sim emits a change `observed` for `name`:
  1. If an active entry exists and `StateValueComparer.AreEqual(observed, entry.ExpectedValue, tol)`:
     - Suppress the echo (do not broadcast back to peers) and consume/keep until settled.
  2. If `observed` does **not** match `ExpectedValue` (for example, the pilot actively turned the knob to a *different* value, or an intermediate animation frame occurred):
     - For a `skp:` cross-variable trigger (e.g., `L:PFD_CDI_Source` triggering `H:AS1000_PFD_SOFTKEYS_6`, which is stateless), preserve the targeted stateless skip window with a short TTL.
     - For a genuinely different pilot input on a stateful var after the write, allow it to propagate instead of silently eating it!

### 1.4 Closed-Loop Post-Apply Verification & Bounded Retries
Many MSFS switches/knobs cannot be set directly and rely on `INC`/`DEC` or `TOGGLE` events in YAML, e.g.:
```yaml
- get: L:MY_MULTIPOS_KNOB
  set: "value > current ? '(>K:KNOB_INC)' : '(>K:KNOB_DEC)'"
```
Previously, receiving `value = 4` when `current = 1` would only fire **one** `KNOB_INC`, leaving Slave at `2` forever!

With closed-loop verification:
1. Track the latest `DesiredTarget` per variable (superseded immediately if a newer remote update arrives or if the local user changes the control).
2. After applying `def.Set(target, currentValue)` (where `currentValue` is always the latest readback), schedule a verification check after `VerifyDelay` (default ~200 ms, configurable per YAML link via `verify_ms:` / `max_retries:`).
3. When the check fires:
   - If local `currentValue` matches `DesiredTarget` within tolerance → **done**.
   - If local `currentValue` still differs and `attempt < maxRetries` (default `3`, configurable higher for multi-detent rotary knobs) → re-evaluate `def.Set(target, currentValue)` and re-apply!
   - If retries are exhausted → log a structured convergence warning (`[StateSync] Variable {Name} failed to converge: local={Local}, target={Target}`) and stop (reconciliation will still surface persistent drift without infinite spam).

> Note: Stateless events (`H:`, `K:`) have no readable state and therefore bypass pre-apply equality and post-apply verification (they remain pure impulse forwards).

### 1.5 Initial Full State Snapshot on Peer Join
When `INetwork.Peers` reports a **newly connected peer** (and we are Master, or when a Slave connects and requests a snapshot):
- **Slave → Master**: Sends `StateSnapshotRequest(ProfileName)` upon connecting (and whenever a new profile is loaded while connected as Slave).
- **Master → Slave**: Responds with `StateSnapshot(ProfileName, Entry[])` containing all currently known stateful values (`master` + `shared` definitions that have emitted at least one local value).
- **Slave receives `StateSnapshot`**:
  - Verifies profile match (logs warning if aircraft profile differs).
  - Applies every entry through the same **pre-apply state check** — only variables that actually differ from Master are written! This avoids flooding the sim with hundreds of unnecessary RPN executions on join.

### 1.6 Periodic State Reconciliation (Anti-Entropy Digest)
Even with reliable TCP/UDP channels for `shared:` vars and unreliable channels for `master:` vars, drift can occur from dropped `master:` packets, sim pauses, aircraft auto-resets, or missed transitions.
- Every `ReconcileInterval` (e.g., 5 seconds), **Master** computes a deterministic 64-bit FNV-1a digest over all currently tracked stateful variables `(Name, CanonicalQuantizedValue)` sorted by name, and sends `StateDigest(ProfileName, Revision, Hash, VariableCount)`.
- **Slave** computes its own local digest over the exact same set of definitions:
  - If `localHash == masterHash` → **0 bytes extra traffic, everything is in sync!**
  - If `localHash != masterHash` (and no local edit occurred in the last 1 second) → Slave sends `StateDiffRequest(ProfileName)` (throttled, e.g., at most once every 5 s).
  - Master responds with a `StateSnapshot` (or chunked snapshot) so Slave repairs only the mismatched variables.
- **Future UI hook**: Expose live `SyncHealth` (`Synced`, `Converging`, `OutOfSyncCount`) so the Avalonia UI can display sync status and a manual "Force Resync" button.

### 1.7 Optional YAML Extensions (100% Backwards-Compatible)
Existing aircraft YAML profiles continue to work with zero changes. Profiles can optionally specify per-link tuning:
```yaml
shared:
  - get: L:SOME_ROTARY_KNOB
    set: "value > current ? '(>K:KNOB_INC)' : '(>K:KNOB_DEC)'"
    eps: 0.01          # optional numeric comparison tolerance
    verify: true       # default true for stateful vars, false for H:/K:
    max_retries: 8     # optional bounded retries for multi-step knobs
    verify_ms: 150     # optional settle time before readback check
```

---

## Phase 3 Research Notes: FMS, Avionics & Internal Touchscreen Checklists (e.g., PMDG 777 ECL)

### Why PMDG 777's Internal Touchscreen Checklist Is Different from Stock HTML Gauges
The user specifically highlighted the **PMDG 777 internal touchscreen checklist (Electronic Checklist / ECL)** as a key target. Researching how PMDG aircraft are built in MSFS reveals a critical architectural distinction:

1. **PMDG 777 runs a compiled C++/WASM avionics & systems core**, NOT a Working Title HTML/JS gauge for the MFD/ECL/CDU.
   - Therefore, `FsCopilot.Bridge`'s `VCockpit.js` / `events.js` DOM hook **does NOT see** PMDG 777 ECL screen touches or CDU button presses!
   - Instead, PMDG exposes cockpit interactions via:
     - **Custom K-events (`>K:#69632+offset`, i.e., `THIRD_PARTY_EVENT_ID_MIN + EVT_*`)** — already partially handled in `Coordinator.cs` (`expression.Contains(">K:#")`).
     - **PMDG L-Vars** (knob/switch/button animation & position state, e.g., `L:switch_*_77X`).
     - **PMDG SimConnect Client Data Areas** (`PMDG_777X_Data`, `PMDG_777X_CDU_0`, `PMDG_777X_CDU_1`, `PMDG_777X_CDU_2` when `EnableDataBroadcast=1` and `EnableCDUBroadcast.0=1` are set in `777_Options.ini`).

2. **How PMDG 777 ECL (Electronic Checklist) Works**:
   - The pilot interacts with the ECL via the **Cursor Control Device (CCD)** (left/right touchpad + select buttons) or **direct touchscreen clickspots** on the MFD lower/inboard DU, plus the `CHKL` button on the DSP (Display Select Panel) and `NORMAL` / `NON-NORMAL` / `CHKL RESET` / `ITEM OVRD` softkeys.
   - **Challenge**: Moving a cursor with relative touchpad deltas (`CCD`) and pressing "Select" is pure input replay — if Pilot A's cursor is on item 3 and Pilot B's cursor is on item 2, pressing Select checks off the wrong item!
   - **State-Sync Options for PMDG 777 ECL & FMS/CDU**:
     1. **Display / Mode State via LVars & PMDG Data Broadcast**: Sync DSP page selection (`CHKL`, `ENG`, `STAT`, `ELEC`, etc.) and all cockpit switch/system states so **auto-sensed ("closed-loop") checklist items** on the 777 ECL automatically turn green on both sims! (A huge percentage of PMDG 777 ECL items are *sensed* directly from aircraft switch/system states — fixing Phase 1 state sync immediately makes all sensed ECL items stay in sync!)
     2. **PMDG CDU Screen State Verification (`PMDG_777X_CDU_0/1/2`)**: When `EnableCDUBroadcast` is enabled in `777_Options.ini`, PMDG broadcasts the full 24×14 character grid of each CDU over SimConnect Client Data. FS Copilot can hash/compare the CDU page header & scratchpad between Master and Slave to detect FMS desyncs immediately and verify CDU key presses actually landed on the expected page!
     3. **Manual (Non-Sensed) ECL Items & Cursor Sync**:
        - Check whether PMDG 777 exposes ECL cursor coordinates / active checklist page / manual-item-checked LVars or SimConnect data in MSFS 2024.
        - Where ECL touchscreen/CCD clickspots map to discrete custom `K:#` events (`EVT_DSP_*`, `EVT_EFIS_*`, `EVT_MFD_*`, `EVT_CDU_*`), ensure ordered reliable delivery + Phase 1 state verification on every readable LVar/ClientData field, and avoid relying on relative cursor drift (prefer direct touchscreen click events or reset-to-top anchor when syncing ECL selection).
        - For **PMDG EFB (Universal Flight Tablet)**, which *is* an HTML/JS Coherent instrument, Phase 3's improved context-aware DOM/state hook in `events.js` applies directly.

3. **Working Title / Stock HTML Avionics (G1000 NXi, G3000/5000, ProLine 21, Boeing/Airbus WT)**:
   - Upgrade `CommBus` bridge (`FSC_BUS_IN`/`FSC_BUS_OUT`) with **message chunking** (lifting the 512-byte `StrMsg` ceiling) so full flight plan JSON snapshots, VNAV constraints, and `UserSetting` maps can be synced directly from the WT `EventBus` / `FlightPlanner`.
   - Upgrade `events.js` to use stable selectors (`id`, `data-*`, `aria-label`, text hash) + element state sync (`checked`, `value`, `selectedIndex`) instead of fragile sibling-index click replay.

---

## Phase 1 Implementation Notes & Edge Cases Discovered

Phase 1 has been implemented and verified with a 15-test automated suite (`FsCopilot.Tests`). Key engineering findings discovered during implementation and testing:

1. **WASM `FSC_EXE` Client Data Definition Mismatch (Fixed)**
   - `FsCopilot.Bridge.Wasm/wasm_module.cpp` originally allocated `def_exe` with `sizeof(fsc::protocol::var_set)` (200 bytes) instead of `sizeof(fsc::protocol::str_msg)` (512 bytes). Fixed to `sizeof(fsc::protocol::str_msg)`.
   - *Note*: The WASM binary (`FsCopilot.Bridge.Wasm`) will need to be recompiled with the MSFS SDK toolchain when packaging a release.
2. **Duplicate `get:` Entries in Existing Profiles**
   - Stock modules like `Definitions/modules/AS_G1000_NXi.yaml` and `PMS50_GTN_650-750.yaml` define the same `get:` variable multiple times with different `set:` expressions (e.g., `A:COM TRANSMIT:1` firing both `PILOT_TRANSMITTER_SET` and `COPILOT_TRANSMITTER_SET`).
   - Grouping links by `(Get, Shared)` in `Coordinator` ensures only **one** SimConnect subscription and **one** `Update` packet is sent per change, while all bound `set:` expressions still execute on the receiver.
3. **Convergence Registration Ordering (`PendingTarget` Before Execution)**
   - `PendingTarget` must be registered *before* executing the simulator write (`ExecuteLinkDefinitions`). Otherwise, fast/synchronous intermediate readbacks from stepped rotary knobs (e.g., `1 → 2` on the way to `4`) arrive before `PendingTarget` exists and get mistakenly echoed back to Master as a local pilot override.
4. **Intermediate Stepped Values vs. Genuine Pilot Override**
   - While converging toward `TargetValue`, any local readback strictly closer to `TargetValue` (or the very first SimConnect readback when `!HasCurrentValue`) is treated as in-flight convergence progress and suppressed from rebroadcasting.
   - Any local readback moving *away* from `TargetValue` immediately cancels `PendingTarget`, clears echo suppression, updates `SyncStatus`, and broadcasts the pilot's input.
5. **Network Schema Compatibility**
   - Three new reliable packets (`StateSnapshotRequest`, `StateSnapshot`, `StateDigest`) are registered on `INetwork`. Because `Codecs.Schema` hashes registered packet contracts, both peers automatically enforce version compatibility at connect time.

---

## Phase 3 Implementation Notes (CommBus Chunking, State-Aware HTML & PMDG 777 CDU/ECL)

1. **Transparent `CommBus` Chunking (`CommBusChunker.cs` + `bus.js`)**
   - Lifts the 512-byte `StrMsg` ceiling without breaking WASM struct compatibility: payloads ≤ 480 bytes pass through unchanged; larger payloads split into `{"type":"chunk","id","i","n","d"}` frames and reassemble on both JS and C# sides with 5-second stale buffer eviction.
2. **State-Aware HTML / EFB / Checklist Sync (`events.js`, `hook.js`, `Interact`)**
   - `events.js` now prefers semantic identifiers (`id`, `data-testid`, `data-id`, `data-key`, `name`) over fragile sibling-index hashes.
   - Syncs explicit control state (`checked` for checkboxes/radios, `select` for dropdowns, `input` for text/textarea, and post-click `aria-checked`/`aria-pressed`/`aria-selected`/`.checked` state) with **pre-apply state checks** so already-matching toggles are never inverted.
   - Supports `dom_snapshot_req` / `dom_snapshot` over the chunked `CommBus` to converge HTML EFB/checklist form controls.
3. **PMDG 777 CDU & ECL Verification (`PmdgCduScreen.cs`, `PmdgAvionicsSyncService.cs`)**
   - Parses PMDG's exact 1009-byte column-major `PMDG_777X_CDU_0/1/2` SimConnect Client Data Area (`24×14×3 + 1`).
   - Broadcasts debounced CDU page/content digests from Master → Slave and verifies Slave's CDU & ECL display state live in the UI. See [PMDG_777_SYNC.md](PMDG_777_SYNC.md).


