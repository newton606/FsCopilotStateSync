# EFB Synchronization Across PMDG 777, iniBuilds A350 & Fenix A320

This document provides an honest technical breakdown of **what is synced**, **what is partially synced**, and **what cannot be synced directly** across the three target aircraft EFBs.

---

## Side-by-Side Comparison

| Aircraft & EFB | EFB Rendering Engine | Aircraft Outcomes Synced? (Fuel, Payload, Doors, Ground Equip, GSX) | UI Clicks / Forms Synced? | Charts / Navigraph / SimBrief Login Synced? |
|---|---|---|---|---|
| **PMDG 777** (Universal Flight Tablet / UFT) | **HTML/JS Coherent GT** (`isInteractive = true`) | **Yes** (Phase 1 state sync + Phase 2 GSX) | **Partial/Yes** — Phase 3 upgraded `events.js` syncs DOM buttons, checkboxes, selects, inputs with semantic IDs & pre-apply state checks | **No** (per-user OAuth tokens & local Coherent cache; each pilot logs into their own account) |
| **iniBuilds A350** (OIS — Onboard Information System) | **Hybrid WASM-rendered touchscreen** + `L:INI_OIS_*` LVars | **Yes** (Phase 1 state sync + Phase 2 GSX + `IniA350SyncService` Slave OIS auto-GSX guards) | **Limited** — WASM-rendered touchscreen widgets do not expose HTML DOM nodes; only exposed LVars/events sync | **No** (per-user Navigraph/SimBrief auth; and Captain/FO have separate physical OIS screens in the real A350) |
| **Fenix A320 Family** (Fenix EFB) | **Embedded Chromium/Coherent WebView** backed by local server `http://localhost:8083` (`FenixSystem.exe`) | **Yes** (Phase 1 state sync + Phase 2 GSX + `FenixA320SyncService` FCU & Circuit Breakers) | **Partial** — Coherent WebView DOM interactions work if interactive, or via Fenix's local API/LVars; heavy React/canvas views can diverge if on different pages | **No** (per-user Navigraph/SimBrief tokens; both pilots should import the same SimBrief OFP or let Master drive fuel/payload/GSX) |

---

## Key Practical Recommendations for Shared Cockpit Crews

1. **Sync Outcomes, Not Charts**:
   - In real airline multi-crew operations (especially on the A350 with separate Left/Right OIS and on the 777/A320 with personal iPads/EFBs), Captain and FO look at **different EFB pages** simultaneously (e.g., Captain has Airport Moving Map open while FO runs Takeoff Performance).
   - Because FS Copilot syncs the **actual aircraft states** (fuel tanks, payload stations, doors, ground power/air, GSX services, FMS/FCU, circuit breakers), each pilot can freely use their own charts/performance calculator without fighting over which page the EFB is displaying.
2. **Preventing Double-Loading (Master = Ground Ops Authority)**:
   - On **iniBuilds A350**, `IniA350SyncService` automatically disables Slave's `L:INI_OIS_GSX_AUTO_*` flags while connected so Slave's OIS doesn't independently re-trigger fuel/boarding.
   - On **Fenix A320** and **PMDG 777**, let **Master** trigger Mass & Balance / GSX loading; Phase 1's state sync + Phase 2's GSX sync keep Slave's aircraft weights, fuel, doors, and visual ground equipment aligned.
3. **Future Option for Deep Fenix EFB Sync**:
   - Because Fenix hosts its EFB at `http://localhost:8083` (WebSocket/HTTP state API), a future optional adapter could mirror Fenix EFB app state (Mass & Balance inputs, Takeoff Perf inputs, Failures panel) directly over FS Copilot's network without relying on DOM clicks — if crews specifically want mirrored Fenix EFB screens.
