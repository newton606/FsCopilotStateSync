# PMDG 777 Shared Cockpit Sync Guide (CDU, Electronic Checklist & UFT EFB)

## 1. Why the PMDG 777 Requires a Hybrid Sync Strategy

Unlike stock/Working Title MSFS aircraft whose avionics run in HTML/JS (Coherent GT), the **PMDG 777** runs a compiled **C++/WASM avionics & systems engine**:

| PMDG 777 Subsystem | Runtime Technology | How FS Copilot Syncs It |
|---|---|---|
| **Overhead / Pedestal / MCP / EFIS / Autoflight** | WASM + LVars + custom `K:#69632+` events | **Phase 1 State Sync Engine** (pre-apply check, closed-loop stepped verification for rotaries, peer-join snapshot, periodic anti-entropy digest) |
| **Electronic Checklist (ECL) — Closed-Loop (Sensed) Items** | Auto-sensed directly from aircraft switch/system states | **Automatically stays in sync** via Phase 1 aircraft state sync (no extra ECL clicks needed!) |
| **Electronic Checklist (ECL) — Open-Loop (Manual) Items & DSP Page** | MFD Lower/Inboard DU + CCD / touchscreen clickspots | Custom `K:#` events + **Phase 3 `PmdgAvionicsSyncService`** ECL page/context verification |
| **CDU L / R / C (FMC)** | WASM + official SimConnect Client Data (`PMDG_777X_CDU_0/1/2`) | **Phase 3 `PmdgAvionicsSyncService`** parses the 24×14 CDU screen grid, hashes page/content, and alerts immediately if Master & Slave CDUs diverge |
| **Universal Flight Tablet (UFT / EFB)** | HTML/JS Coherent Instrument | **Phase 3 upgraded `events.js` + chunked `bus.js`** (semantic IDs, checkbox/select/input pre-apply state checks, and DOM state snapshots) |

---

## 2. Enabling PMDG 777 SDK Broadcast (One-Click In-App Toggle or Manual)

FS Copilot automatically detects installed PMDG 777 work folders across MSFS 2024 & MSFS 2020 (MS Store and Steam) via `PmdgOptionsManager` and displays a **PMDG 777 SDK flags: Enable / Disable** toggle directly in the main window.

Clicking **Enable** non-destructively writes the following under `[SDK]` in `777_Options.ini` (preserving all other sections and settings) — reload the 777 in MSFS after toggling:

```ini
[SDK]
EnableDataBroadcast=1
EnableCDUBroadcast.0=1
EnableCDUBroadcast.1=1
EnableCDUBroadcast.2=1
```

Once enabled:
- FS Copilot automatically detects any aircraft whose name contains `PMDG` and `777`.
- `SimClient.StreamClientData<PmdgCduRawScreen>` subscribes read-only to `PMDG_777X_CDU_0`, `PMDG_777X_CDU_1`, and `PMDG_777X_CDU_2` (exact 1009-byte column-major 24×14 PMDG SDK layout).
- Master debounces CDU screen changes (250 ms) and broadcasts a compact `PmdgCduDigest` (`CduIndex`, `Powered`, `PageTitle`, `Scratchpad`, `ScreenHash`).
- Slave compares against its own CDU screen and displays live status in the main window:
  - `PMDG 777 CDU/ECL: Verified in sync`
  - `PMDG 777: CDU-L page mismatch (Master: 'ACT RTE 1 LEGS', Local: 'INIT REF')`
  - `PMDG 777: CDU-L content differs on 'PERF INIT'`
  - `PMDG 777: CDU-L: Enable EnableCDUBroadcast in 777_Options.ini`

---

## 3. Tuning PMDG 777 YAML Profiles with Phase 1 Closed-Loop Controls

See [Definitions/modules/PMDG_777_ECL.yaml](../Definitions/modules/PMDG_777_ECL.yaml) for a ready-to-customize template using Phase 1's optional per-link fields (`verify`, `max_retries`, `verify_ms`, `eps`) with PMDG's `>K:#69632+offset` custom events.
