# iniBuilds A350 Shared Cockpit Sync Guide

## 1. Architecture of the iniBuilds A350 in MSFS 2024

The **iniBuilds A350 (-900 / -1000 / ULR)** uses a hybrid WASM + HTML/Coherent architecture:

| Subsystem | Runtime | Sync Strategy in FS Copilot |
|---|---|---|
| **Overhead, Pedestal, FCU, EFIS, Flight Controls** | WASM + `L:INI_*` LVars + `A:` SimVars | **Phase 1 Core State Sync Engine** (`Definitions/modules/INI_A350.yaml`) with pre-apply state checks, closed-loop rotary verification, peer-join snapshot, and periodic anti-entropy digest |
| **FCU Managed vs. Selected Verification** | `L:INI_AIRSPEED_IS_MANAGED`, `L:INI_HEADING_IS_MANAGED`, `L:INI_ALTITUDE_IS_MANAGED`, `L:INI_FCU_HDG_TRK_MODE`, `L:INI_FCU_ALTITUDE_STEP`, `L:INI_AP1/2/ATHR` | **`IniA350SyncService`** broadcasts compact 17-byte `IniA350FcuDigest` packets from Master → Slave and surfaces any Airbus managed/selected or target divergence immediately in the UI |
| **ECAM Electronic Checklist (C/L) — Sensed Items** | Auto-sensed from aircraft switches & systems | **Automatically stays in sync** via Phase 1 verified aircraft state sync |
| **ECAM Electronic Checklist (C/L) — Manual Items & KCCU** | SD / ECAM interactive checklist | **`IniA350SyncService`** tracks `L:INI_ECAM_PAGE` / `L:INI_ECAM_CL_OPEN` context so Slave knows if Master opened the C/L page (with optional auto-alignment expression) |
| **OIS (Onboard Information System / EFB)** | HTML/JS Coherent + `L:INI_OIS_*` | **Phase 3 state-aware `events.js` + chunked `bus.js`** for form/checkbox state + **`IniA350SyncService` Slave OIS Auto-GSX Guards** (`L:INI_OIS_GSX_AUTO_*` disabled on Slave while connected, restored on disconnect/`TakeControl`) |
| **GSX Pro Ground Services** | Couatl + OIS integration | **Phase 2 `GsxSyncService`** (with version-mismatch confirmation gate & Slave fuel/payload/doors conflict guards) |

---

## 2. Why Airbus FCU Mode Verification Matters

A classic Airbus shared-cockpit bug is **managed vs. selected desync** (e.g., Master pulls HDG to Selected `270`, Slave stays in Managed NAV `---•`, or Master is in `TRK/FPA` while Slave is in `HDG/VS`, or ALT knob step `100` vs `1000`).

`IniA350SyncService` continuously monitors Master's FCU state (`IniA350FcuDigest`) and compares it on Slave, immediately surfacing specific diagnostics in the main window:
- `iniBuilds A350: FCU SPD mode mismatch (Master: Managed)`
- `iniBuilds A350: FCU HDG mode mismatch (Master: Selected)`
- `iniBuilds A350: FCU mode mismatch (Master: TRK/FPA)`
- `iniBuilds A350: FCU ALT step mismatch (Master: 1000)`
- `iniBuilds A350: FCU ALT target mismatch (Master: 12000, Local: 10000)`
- `iniBuilds A350: ECAM Checklist open on Master (open C/L on SD)`

---

## 3. Verifying Profile LVars in `--dev`

Because iniBuilds updates LVar names occasionally between A350 patches, launch `FsCopilot.exe --dev` with the A350 loaded to inspect live variables in [Definitions/modules/INI_A350.yaml](../Definitions/modules/INI_A350.yaml) and adjust any variant-specific bindings as needed.
