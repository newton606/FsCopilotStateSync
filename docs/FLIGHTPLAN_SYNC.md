# Shared SimBrief OFP & Route Import Synchronization

## Overview

`FlightPlanSyncService` eliminates the classic shared-cockpit SimBrief/FMS route desync where Captain and First Officer have different SimBrief Pilot IDs or forget to import the exact same flight plan.

## How It Works

1. **Master enters their SimBrief Username or Pilot ID** in the main window and clicks **Sync OFP**.
2. `SimBriefFetcher` fetches the active OFP from SimBrief's public read-only JSON endpoint (`https://www.simbrief.com/api/xml.fetcher.php?username|userid=...&json=1`, no login or API key needed) and concurrently downloads:
   - **PMDG `.rte`** flight plan (`fms_downloads.pmd.link`)
   - **PMDG `.wx`** wind uplink (`fms_downloads.pmw.link`)
   - **MSFS `.pln`** XML flight plan (`fms_downloads.mfs.link`)
3. Master broadcasts `SharedFlightPlanPacket` reliably to all connected peers — and **automatically pushes it to any Slave joining later**.
4. `FlightPlanDeployer` automatically deploys the route files locally on both Master and Slave:

| Aircraft | Automatic Behavior on Slave |
|---|---|
| **PMDG 777** | Saves `{CO_ROUTE}.rte` into every detected `pmdg-aircraft-77*\work\Flightplans\` folder and `{ORIG}{DEST}.wx` into `work\WX\`. Slave simply enters the displayed **CO ROUTE** (e.g. `KJFKEDDF01`) — works even if Slave has no SimBrief account! |
| **Stock / Working Title Avionics** (G1000 NXi, G3000/5000, CJ4, etc.) | Saves `{CO_ROUTE}.pln` into `%LOCALAPPDATA%\FsCopilot\FlightPlans\` and loads it directly into MSFS via SimConnect `FlightPlanLoad`! |
| **Fenix A320 & iniBuilds A350** | Displays the synced OFP briefing (`Origin → Dest`, `CRZ FL`, `CI`, `PAX`, `CO RTE`) plus Master's SimBrief ID so Slave can import the exact same flight, while `FenixA320SyncService` / `IniA350SyncService` + Phase 1 state sync keep FCU, switches, fuel, payload, and GSX aligned. |

## Security & Robustness
- All CO ROUTE filenames are strictly sanitized to `[A-Z0-9_-]` before writing to disk (preventing path traversal).
- Downloaded `.rte`/`.wx`/`.pln` files are capped at 256 KB with a 12-second HTTP timeout.
- SimConnect `FlightPlanLoad` is intentionally skipped on custom WASM/external-FMC airliners (PMDG, Fenix, iniBuilds A350) so it never interferes with their custom flight management engines.

---

## Departure & Arrival Airport Scenery Addon Check

Whenever an OFP is imported/synced (or when a new peer joins with an active OFP), `SceneryCheckService` + `SceneryScanner` automatically inspect both pilots' installed MSFS `Community`, `Official`, and `StreamedPackages` folders for `content_type: "SCENERY"` addons matching the flight plan's **Departure (`DEP`)**, **Arrival (`ARR`)**, and **Alternate (`ALT`)** ICAO codes:

- **Exact match** (both Default MSFS or same scenery & version): Displays `Scenery: KJFK ✓, EDDF ✓`.
- **Addon or version mismatch** (e.g., Master has `iniBuilds KJFK (v1.2.0)` and Slave has `Default MSFS`, or different scenery versions): Displays an amber warning banner detailing each airport discrepancy with **Recheck** and **Accept Discrepancies** buttons so both pilots can review and explicitly accept elevation/gate differences before pushback or GSX operations.

