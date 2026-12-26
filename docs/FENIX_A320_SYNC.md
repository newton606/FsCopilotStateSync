# Fenix A320 Family (A319 / A320 / A321) Shared Cockpit Sync Guide

## 1. Architecture Overview

The **Fenix A319 / A320 / A321** runs an external desktop systems engine (`FenixSystem.exe`) communicating with MSFS via SimConnect + LVars (`L:S_*`, `L:N_*`, `L:I_*`, `L:E_*`), plus an embedded local web server (`http://localhost:8083`) that renders the Fenix EFB inside the cockpit tablet.

| Subsystem | Sync Strategy in FS Copilot |
|---|---|
| **FCU, EFIS, Overhead, Pedestal, Engines, Brakes** | **Phase 1 Core State Sync Engine** ([FENIX_A320.yaml](../Definitions/modules/FENIX_A320.yaml)) with pre-apply checks, closed-loop rotary verification, join snapshots, and periodic anti-entropy |
| **FCU Managed vs. Selected Mode Verification** | **`FenixA320SyncService`** broadcasts compact `FenixFcuDigest` packets (`L:I_FCU_*`, `L:N_FCU_*`) Master → Slave and alerts immediately on Airbus Managed/Selected or target mismatch |
| **Functional Circuit Breakers (49VU & 121VU–125VU)** | **`FenixA320SyncService`** monitors 47+ core functional `L:S_OH_CB_*` breakers bidirectionally with pre-apply checks, value-aware echo suppression, and **sparse peer-join snapshots** (Master only pushes pulled breakers, avoiding 200+ no-op writes on join) |
| **Airbus Dual-Input & Sidestick Priority** | **`FbwDualControlService`** + **`DualInputMixer`** (real algebraic summing, 5% deadzone, `"DUAL INPUT"` alert, Priority Takeover PB `"PRIORITY LEFT/RIGHT"` with 40 s latch & 300 ms failsafe) |
| **GSX Pro Ground Services** | **Phase 2 `GsxSyncService`** with version-mismatch approval gate and Slave conflict guards |
| **Fenix EFB** | See [EFB_SYNC_RESEARCH.md](EFB_SYNC_RESEARCH.md) |

---

## 2. Circuit Breaker Sync Details

Fenix exposes functional circuit breakers as individual `L:S_OH_CB_*` / `L:S_RP_CB_*` LVars (`0 = pushed/in`, `1 = pulled/popped`):
- On baseline startup, pushed-in breakers (`0`) generate **zero** network traffic.
- When either pilot pulls or resets a breaker (or a simulated Fenix failure pops one on Master), `FenixBreakerUpdate` syncs it immediately with echo suppression.
- When a Slave joins mid-flight, Master sends a compact `FenixBreakerSnapshot` containing only the currently pulled breakers; Slave pulls matching breakers and pushes in any stale pulled ones.
- The main window status bar displays live pulled-breaker counts (e.g., `Fenix A320: Verified in sync (2 CBs pulled)`).
