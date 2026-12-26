# Dual-Pilot Fly-By-Wire (FBW) Control Research (Airbus A320 / A330 / A350)

## 1. Feasibility Summary

**Yes — real Airbus-style dual-pilot FBW control is technically possible** without relying on the manual desktop "Take Control" button, by running a single authoritative flight-dynamics host (matching the aircraft's single ELAC/PRIM flight computer) combined with a **networked Dual-Input Sidestick Mixer & Priority Controller**.

---

## 2. Real Airbus FBW Sidestick Logic to Model

In a real Airbus A320/A330/A350 cockpit, Captain and First Officer sidesticks are **mechanically decoupled**:

1. **Normal Dual-Input Mode (Algebraic Summing + Clamping)**
   - Both sidesticks are active simultaneously:
     - `EffectivePitch = Clamp(CptPitch + FoPitch, -1.0, +1.0)`
     - `EffectiveRoll  = Clamp(CptRoll  + FoRoll,  -1.0, +1.0)`
     - `EffectiveRudder = Clamp(CptRudder + FoRudder, -1.0, +1.0)`
   - **Deadzone**: Both inputs pass through a configurable deadzone (e.g. `5%`) so resting hardware noise does not bias the other pilot or cause false alerts.
   - **"DUAL INPUT" Alert**: Triggered whenever `|Cpt| > deadzone` **and** `|Fo| > deadzone` simultaneously (repeating voice alert every ~5 s + green `CAPT` / `F/O` priority lights).

2. **Sidestick Priority Takeover Pushbutton (Instinctive Disconnect / Priority PB)**
   - Pressing **Priority PB** on either stick grants that pilot exclusive control (deactivating the other stick):
     - Captain press → `"PRIORITY LEFT"` (FO stick ignored).
     - FO press → `"PRIORITY RIGHT"` (Captain stick ignored).
   - **40-Second Latch**: Holding Priority PB for `>= 40 s` latches priority permanently until either pilot presses a Priority PB again.
   - **Last-Pressed Wins**: The deactivated pilot can always reclaim control by pressing their own Priority PB.

3. **Autopilot Disconnect Threshold**
   - Deflecting either active sidestick beyond `~50%` pitch/roll disconnects Autopilot (handled naturally by the host aircraft's FBW once the mixed command is injected).

4. **Thrust Levers**
   - Unlike sidesticks, Airbus thrust levers (`IDLE`/`CL`/`FLX-MCT`/`TOGA`) do **not** sum; they use **last-moved / active-pilot detent** ownership.

---

## 3. Architecture Within FS Copilot

Two MSFS physics engines cannot run independently without drifting apart, so **one PC remains the flight-physics host** while the second pilot's physical stick/pedals stream into the host's `DualInputMixer`:

```
FO (Slave PC)                                  CAPTAIN (Master PC — Physics/FBW Host)
─────────────                                  ──────────────────────────────────────
Read FO hardware axes                          Intercept Captain hardware axes
(SimConnect mask or HID)                       (SimConnect HIGHEST_MASKABLE or HID)
        │                                                      │
        ▼ (30–50 Hz Sequenced UDP)                             ▼
  PilotAxisInput(Pitch, Roll, Rudder, PriorityPb) ──▶ ┌──────────────────────┐
                                                      │   DualInputMixer     │
                                                      │ • Deadzone (5%)      │
                                                      │ • Dual Sum / Clamp   │
                                                      │ • Priority L/R/Latch │
                                                      │ • "DUAL INPUT" alert │
                                                      │ • 300ms drop zeroing │
                                                      └──────────┬───────────┘
                                                                 │
                                                                 ▼
                                                 Inject Effective Axis into Host MSFS
                                                 (SimConnect STANDARD priority or
                                                  native aircraft CPT/FO sidestick LVars)
```

---

## 4. Critical Engineering Constraints Found in This Codebase

### A. WASM Interpolation Latency (`wasm_module.h` & `stream_buffer.h`)
Inspection of the current WASM bridge revealed two hardcoded constants that make remote hand-flying sluggish today:
- `FsCopilot.Bridge.Wasm/wasm_module.h:10`: `k_delay_sec = 0.4` (**400 ms** render buffer delay).
- `FsCopilot.Bridge.Wasm/stream_buffer.h:14`: `if (t_local - last_time_ < 0.2)` — thins incoming 20 Hz Physics packets down to **5 Hz** (200 ms spacing)!

Together, a Slave pilot currently experiences **~450–600 ms** visual round-trip delay, which will induce Pilot-Induced Oscillation (PIO) on approach/flare.

**Required Fix for Responsive Dual-Pilot Flying**:
1. Remove the `0.2s` sample thinning in `stream_buffer.h` (accept all 20–30 Hz samples) and reduce `k_delay_sec` to an adaptive/low-latency target (`~0.08–0.12s` on direct P2P).
2. **Optional Hybrid Priority-to-Physics Handover**: When the non-host pilot **latches or takes Priority** (e.g., FO taking control for approach & landing), optionally hand over physics hosting (`MasterSwitch`) automatically while keeping the `DualInputMixer` running on the new host — giving the Pilot Flying **0 ms local stick latency** while the Monitoring Pilot can still Dual-Input or take Priority Left at any instant!

### B. Intercepting Local Hardware Without Axis Fighting
On the host PC, if the local joystick is bound directly in MSFS to `AXIS_ELEVATOR_SET`/`AXIS_AILERONS_SET`, MSFS applies the raw stick before FS Copilot can mix it. Three clean solutions exist:
1. **SimConnect Maskable Input Group (Best zero-rebind option)**: Subscribe to `AXIS_ELEVATOR_SET`, `AXIS_AILERONS_SET`, `AXIS_RUDDER_SET` at `SIMCONNECT_GROUP_PRIORITY_HIGHEST_MASKABLE` with `bMaskable = true` to intercept/swallow raw hardware events, mix with the remote pilot's stick, and re-emit at `SIMCONNECT_GROUP_PRIORITY_STANDARD`.
2. **Aircraft-Native Dual-Sidestick LVars (Aircraft-specific)**: If an aircraft (e.g. iniBuilds A350 / Fenix A320 / FBW A32NX) exposes separate FO sidestick deflection channels inside its WASM, Master only injects FO's axis into the FO channel and the aircraft's own ELAC/PRIM handles summing & callouts natively.
3. **Direct HID / DirectInput Capture**: Read physical stick directly in FS Copilot (user unbinds pitch/roll in MSFS), guaranteeing zero SimConnect axis conflict on custom WASM aircraft that read hardware via DirectInput.

### C. Mandatory Failsafe
If remote `PilotAxisInput` packets stop arriving for **`> 300 ms`** (network hiccup or peer disconnect), the host's `DualInputMixer` must immediately zero out the remote pilot's axes and release remote priority so a disconnected peer never leaves a stick deflected.
