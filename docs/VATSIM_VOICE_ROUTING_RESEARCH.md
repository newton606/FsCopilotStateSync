# VATSIM / vPilot Single-Client Voice Routing Research

## 1. Feasibility Summary

**Technically: Yes — 100% possible** to route both pilots' ATC radio transmissions (and optionally ATC receive audio) through a **single vPilot client running on the Host PC** using FS Copilot's existing P2P/Relay UDP network.

> **VATSIM Code of Conduct Note:**
> Before using single-client voice routing on the live VATSIM network, be aware of VATSIM CoC **A4** (account/CID usage). Under VATSIM shared-cockpit guidance, the standard compliant setup is for the second pilot to connect in **Observer mode** (listening to ATC on their own vPilot) rather than transmitting under another member's CID. Verify current VATSIM shared-cockpit policy before routing a second person's voice through a single CID on VATSIM. (For private networks, IVAO/PilotEdge/local ATC, or receive-only ATC relay, there is no CID issue.)

---

## 2. Why Native vPilot Integration Needs a Virtual Audio Device + Virtual PTT

vPilot (and Audio for VATSIM / AFV) does **not** expose a plugin SDK or network API for injecting raw PCM microphone frames directly into its transmitter. Instead, vPilot reads:
1. **Microphone audio** from a standard Windows Recording Device (WASAPI).
2. **Push-To-Talk (PTT)** from a Windows keyboard hotkey or joystick button.
3. **Radio frequencies & TX/RX selection** from the Host's MSFS SimVars (`COM ACTIVE FREQUENCY:1/2`, `COM TRANSMIT:1/2`, `COM RECEIVE:1/2`), which FS Copilot already synchronizes.

---

## 3. Recommended Technical Architecture

```
SLAVE PC                                            HOST PC (runs vPilot)
────────                                            ─────────────────────
[Slave Mic (WASAPI)]                                [Host Mic (WASAPI)]
        │                                                    │
  (Slave VATSIM PTT held)                                    ▼
        │                                           ┌────────────────────┐
        ▼                                           │  FS Copilot Mixer  │
[Opus Encode 20ms] ──UDP VoiceTxPacket────────────▶ │ (Host Mic + Slave) │
                   ──UDP PttState(Down/Up)────────▶ └─────────┬──────────┘
                                                              │
                                         ┌────────────────────┴────────────────────┐
                                         ▼                                         ▼
                                [VB-Cable Input]                     [Win32 SendInput PTT]
                                         │                            (e.g. F20 key down/up
                                         ▼                             + 400ms dead-man timer)
                                [vPilot Mic Device] ◀──────────────────────────────┘
                                         │
                             (Optional RX Return: Windows 10/11
                              WASAPI Process Loopback on vPilot.exe)
                                         │
[Slave Headset] ◀──UDP VoiceRxPacket─────┘
```

### Key Building Blocks (.NET 9 / Windows)
1. **Audio Capture, Mixing & Playback**:
   - `NAudio` (WASAPI capture/render) + `Concentus` (pure-managed Opus codec, 20 ms frames @ 24 kHz mono ≈ 24 kbps, ~40–60 ms end-to-end latency over `HybridNetwork` unreliable sequenced UDP).
   - **Host Virtual Audio Cable**: Requires a free virtual cable (e.g., **VB-Cable** or VoiceMeeter) on the Host PC only. FS Copilot mixes Host's mic + Slave's remote TX stream into `CABLE Input`, and Host sets vPilot's Microphone to `CABLE Output`.
2. **Remote PTT Trigger + Dead-Man Safety Switch**:
   - Host assigns an unused virtual key (e.g., `F20`–`F24`) as vPilot's PTT hotkey.
   - When Slave presses their FS Copilot VATSIM PTT key, Host receives `VoicePttPacket` and triggers `SendInput(KEYBDINPUT)` down/up on Host.
   - **Mandatory Watchdog**: While Slave PTT is active, Slave sends continuous 20 ms audio/heartbeat packets. If Host receives no packet for **400 ms** (network drop or crash), Host immediately synthesizes PTT **key up** so a stuck mic on VATSIM is impossible.
3. **TX Arbitration (Interlock)**:
   - Only one pilot can hold the virtual VATSIM PTT at a time (if Host is transmitting, Slave gets a subtle local "busy" tone instead of colliding).
4. **Optional ATC Receive (RX) Relay (Slave Needs No vPilot)**:
   - On Windows 10 20H1+ / Windows 11, **WASAPI Application Process Loopback** (`AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK`) lets FS Copilot capture audio *exclusively* from `vPilot.exe` (no extra virtual cable required!) and stream Opus-encoded ATC audio back to Slave.
   - Alternatively, Slave can run vPilot in **Observer mode** to receive ATC directly from AFV with zero extra latency.

---

## 4. Effort & Tradeoffs Summary

| Aspect | Assessment |
|---|---|
| **Network compatibility** | Fits cleanly into `HybridNetwork` (`unreliable: true` Sequenced UDP) |
| **Host setup required** | Install VB-Cable (once) + set vPilot mic to VB-Cable + set vPilot PTT to e.g. `F20` |
| **Slave setup required** | None (just bind a VATSIM PTT key in FS Copilot; vPilot optional) |
| **Latency** | ~40–70 ms over P2P direct (completely natural for ATC voice) |
| **Biggest risk** | Stuck PTT on packet loss (mitigated by 400 ms dead-man timer) + VATSIM CoC A4 compliance |
