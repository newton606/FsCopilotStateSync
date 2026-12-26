namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using Xunit;

public class CoordinatorStateSyncTests
{
    private sealed class DualPeerFixture : IDisposable
    {
        public FakeTimeProvider Time { get; } = new();
        public ManualScheduler Scheduler { get; }
        public InMemoryNetworkBus Bus { get; }
        public FakeSimClient MasterSim { get; } = new();
        public FakeSimClient SlaveSim { get; } = new();
        public MasterSwitch MasterSwitch { get; }
        public MasterSwitch SlaveSwitch { get; }
        public Coordinator MasterCoord { get; }
        public Coordinator SlaveCoord { get; }

        public DualPeerFixture(bool enablePeriodicReconcile = false, int snapshotChunkSize = 100, bool startConnected = true)
        {
            Bus = new(startConnected: false);
            Scheduler = new(Time);
            MasterSwitch = new(MasterSim, Bus.MasterNet);
            SlaveSwitch = new(SlaveSim, Bus.SlaveNet);
            SlaveSwitch.Join(); // Slave joins as slave before connecting (matches MainViewModel)
            if (startConnected) Bus.SetRoutingEnabled(true);

            var opts = new CoordinatorOptions
            {
                MasterVarSampleInterval = TimeSpan.Zero, // immediate in tests
                HEventDelay = TimeSpan.Zero,
                ReconcileInterval = TimeSpan.FromSeconds(5),
                ReconcileQuietWindow = TimeSpan.FromSeconds(1),
                ReconcileRequestCooldown = TimeSpan.FromSeconds(5),
                SnapshotChunkSize = snapshotChunkSize,
                EnablePeriodicReconcile = enablePeriodicReconcile,
                TimeProvider = Time,
                Scheduler = Scheduler
            };

            MasterCoord = new(MasterSim, Bus.MasterNet, MasterSwitch, opts);
            SlaveCoord = new(SlaveSim, Bus.SlaveNet, SlaveSwitch, opts);
        }

        public void LoadBoth(Definitions defs)
        {
            MasterCoord.Load(defs);
            SlaveCoord.Load(defs);
        }

        public void Dispose()
        {
            MasterCoord.Dispose();
            SlaveCoord.Dispose();
            MasterSwitch.Dispose();
            SlaveSwitch.Dispose();
        }
    }

    [Fact]
    public void PreApplyStateCheck_SkipsExecutionWhenSlaveAlreadyMatchesMaster()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("B777", [
            new Definition(shared: true, get: "L:LANDING_LIGHTS", set: "(>L:LANDING_LIGHTS)")
        ]);
        fx.LoadBoth(defs);

        // Both sims start at 1 (float on Slave vs int on Master)
        fx.SlaveSim.EmitVar("L:LANDING_LIGHTS", 1.0f);
        fx.MasterSim.EmitVar("L:LANDING_LIGHTS", 1);

        // Slave was already at 1 -> should NOT execute anything
        Assert.Empty(fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public void BidirectionalSync_SuppressesEcho_ThenAllowsImmediateOppositePilotInput()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("B777", [
            new Definition(shared: true, get: "L:STROBE_SW", set: "(>L:STROBE_SW)")
        ]);
        fx.LoadBoth(defs);

        fx.MasterSim.EmitVar("L:STROBE_SW", 0);
        fx.SlaveSim.EmitVar("L:STROBE_SW", 0);

        // Simulate Slave sim applying executed RPN immediately
        fx.SlaveSim.OnExecute = expr =>
        {
            if (expr == "1 (>L:STROBE_SW)") fx.SlaveSim.EmitVar("L:STROBE_SW", 1.0f);
        };
        fx.MasterSim.OnExecute = expr =>
        {
            if (expr == "0 (>L:STROBE_SW)") fx.MasterSim.EmitVar("L:STROBE_SW", 0.0f);
        };

        fx.Bus.MasterNet.SentPackets.Clear();
        fx.Bus.SlaveNet.SentPackets.Clear();
        fx.MasterSim.ExecutedExpressions.Clear();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Master flips switch to 1 -> Slave applies 1 and emits 1 -> must NOT echo back to Master!
        fx.MasterSim.EmitVar("L:STROBE_SW", 1);

        Assert.Single(fx.SlaveSim.ExecutedExpressions);
        Assert.Equal("1 (>L:STROBE_SW)", fx.SlaveSim.ExecutedExpressions[0]);
        Assert.Empty(fx.Bus.SlaveNet.SentPackets); // no echo back!
        Assert.Empty(fx.MasterSim.ExecutedExpressions);

        // Now Slave pilot immediately flips switch back to 0 (well within 2s TTL)
        fx.SlaveSim.EmitVar("L:STROBE_SW", 0);

        Assert.Single(fx.MasterSim.ExecutedExpressions);
        Assert.Equal("0 (>L:STROBE_SW)", fx.MasterSim.ExecutedExpressions[0]);
    }

    [Fact]
    public void ClosedLoopVerification_ConvergesMultiStepRotaryKnobWithoutEchoingIntermediates()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("B777", [
            new Definition(
                shared: true,
                get: "L:ND_RANGE_KNOB",
                set: "value > current ? '(>K:ND_RANGE_INC)' : '(>K:ND_RANGE_DEC)'",
                verify: true,
                maxRetries: 5,
                verifyMs: 100)
        ]);
        fx.LoadBoth(defs);

        var slaveKnobPos = 1;
        fx.MasterSim.EmitVar("L:ND_RANGE_KNOB", 1);
        fx.SlaveSim.EmitVar("L:ND_RANGE_KNOB", slaveKnobPos);

        fx.SlaveSim.OnExecute = expr =>
        {
            if (expr == "(>K:ND_RANGE_INC)")
            {
                slaveKnobPos++;
                fx.SlaveSim.EmitVar("L:ND_RANGE_KNOB", slaveKnobPos);
            }
            else if (expr == "(>K:ND_RANGE_DEC)")
            {
                slaveKnobPos--;
                fx.SlaveSim.EmitVar("L:ND_RANGE_KNOB", slaveKnobPos);
            }
        };

        fx.Bus.SlaveNet.SentPackets.Clear();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Master turns knob from 1 -> 4
        fx.MasterSim.EmitVar("L:ND_RANGE_KNOB", 4);

        // First step executed immediately: 1 -> 2
        Assert.Equal(2, slaveKnobPos);
        Assert.Empty(fx.Bus.SlaveNet.SentPackets); // intermediate 2 must NOT echo back to Master!

        // Advance virtual time for verify ticks: 2 -> 3 -> 4
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(100));
        Assert.Equal(3, slaveKnobPos);
        Assert.Empty(fx.Bus.SlaveNet.SentPackets); // intermediate 3 must NOT echo back!

        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(100));
        Assert.Equal(4, slaveKnobPos);
        Assert.Empty(fx.Bus.SlaveNet.SentPackets); // converged at 4, no echo!

        // Further ticks do nothing (converged!)
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(500));
        Assert.Equal(3, fx.SlaveSim.ExecutedExpressions.Count);
        Assert.Equal(0, fx.SlaveCoord.CurrentSyncStatus.PendingVerifications);
        Assert.Equal(0, fx.SlaveCoord.CurrentSyncStatus.FailedConvergences);
    }

    [Fact]
    public void ClosedLoopVerification_RetriesDroppedEventAndReportsFailureWhenBoundedRetriesExhausted()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("B777", [
            new Definition(
                shared: true,
                get: "L:GUARDED_SW",
                set: "(>L:GUARDED_SW)",
                verify: true,
                maxRetries: 2,
                verifyMs: 100)
        ]);
        fx.LoadBoth(defs);

        fx.MasterSim.EmitVar("L:GUARDED_SW", 0);
        fx.SlaveSim.EmitVar("L:GUARDED_SW", 0);
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Slave sim ignores all writes (e.g. switch guard closed)
        fx.MasterSim.EmitVar("L:GUARDED_SW", 1);

        // Initial attempt = 1
        Assert.Single(fx.SlaveSim.ExecutedExpressions);
        Assert.Equal(1, fx.SlaveCoord.CurrentSyncStatus.PendingVerifications);

        // Retry 1
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(100));
        Assert.Equal(2, fx.SlaveSim.ExecutedExpressions.Count);

        // Retry 2
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(100));
        Assert.Equal(3, fx.SlaveSim.ExecutedExpressions.Count);

        // Final check -> retries exhausted, marks convergence failure, stops retrying
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(100));
        Assert.Equal(3, fx.SlaveSim.ExecutedExpressions.Count);
        Assert.Equal(0, fx.SlaveCoord.CurrentSyncStatus.PendingVerifications);
        Assert.Equal(1, fx.SlaveCoord.CurrentSyncStatus.FailedConvergences);

        // No infinite retries
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(2));
        Assert.Equal(3, fx.SlaveSim.ExecutedExpressions.Count);
    }

    [Fact]
    public void LocalPilotOverride_CancelsPendingRemoteConvergenceAndBroadcastsPilotValue()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("B777", [
            new Definition(
                shared: true,
                get: "L:HDG_MODE",
                set: "value > current ? '(>K:INC)' : '(>K:DEC)'",
                verify: true,
                maxRetries: 5,
                verifyMs: 100)
        ]);
        fx.LoadBoth(defs);

        fx.MasterSim.EmitVar("L:HDG_MODE", 2);
        fx.SlaveSim.EmitVar("L:HDG_MODE", 2);
        fx.MasterSim.ExecutedExpressions.Clear();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Master commands 5; Slave doesn't immediately reach 5 (stays at 2)
        fx.MasterSim.EmitVar("L:HDG_MODE", 5);
        Assert.Equal(1, fx.SlaveCoord.CurrentSyncStatus.PendingVerifications);

        // Slave pilot moves knob in opposite direction (2 -> 0)
        fx.SlaveSim.EmitVar("L:HDG_MODE", 0);

        // Pending remote target cancelled and pilot's 0 reaches Master!
        Assert.Equal(0, fx.SlaveCoord.CurrentSyncStatus.PendingVerifications);
        Assert.Contains("(>K:DEC)", fx.MasterSim.ExecutedExpressions);

        // Advancing time does NOT keep forcing Slave back to 5
        var slaveExecsAfterOverride = fx.SlaveSim.ExecutedExpressions.Count;
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(1));
        Assert.Equal(slaveExecsAfterOverride, fx.SlaveSim.ExecutedExpressions.Count);
    }

    [Fact]
    public void PeerJoinSnapshot_SyncsOnlyMismatchedStatesInChunks()
    {
        using var fx = new DualPeerFixture(snapshotChunkSize: 2, startConnected: false);
        var defs = Definitions.FromLinks("PMDG_777", [
            new Definition(shared: true, get: "L:SW_1", set: "(>L:SW_1)"),
            new Definition(shared: true, get: "L:SW_2", set: "(>L:SW_2)"),
            new Definition(shared: true, get: "L:SW_3", set: "(>L:SW_3)"),
            new Definition(shared: false, get: "A:FUEL TANK LEFT MAIN LEVEL, Percent Over 100")
        ]);

        fx.LoadBoth(defs);

        // Both pilots perform setup while disconnected
        fx.MasterSim.EmitVar("L:SW_1", 1); // differs from Slave (0)
        fx.MasterSim.EmitVar("L:SW_2", 1); // matches Slave (1)
        fx.MasterSim.EmitVar("L:SW_3", 2); // differs from Slave (0)
        fx.MasterSim.EmitVar("A:FUEL TANK LEFT MAIN LEVEL", 0.75); // differs from Slave (0.50)

        fx.SlaveSim.EmitVar("L:SW_1", 0);
        fx.SlaveSim.EmitVar("L:SW_2", 1);
        fx.SlaveSim.EmitVar("L:SW_3", 0);
        fx.SlaveSim.EmitVar("A:FUEL TANK LEFT MAIN LEVEL", 0.50);

        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.SlaveSim.SetCalls.Clear();
        fx.Bus.MasterNet.SentPackets.Clear();

        // Peers connect -> Master pushes chunked StateSnapshot (4 vars / chunk size 2 = 2 chunks)
        fx.Bus.ConnectBoth();

        // SW_1 and SW_3 executed; SW_2 skipped because Slave was already at 1!
        Assert.Contains("1 (>L:SW_1)", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains("2 (>L:SW_3)", fx.SlaveSim.ExecutedExpressions);
        Assert.DoesNotContain(fx.SlaveSim.ExecutedExpressions, e => e.Contains("L:SW_2"));
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == "A:FUEL TANK LEFT MAIN LEVEL" && StateValueComparer.AreEqual(c.Values[0], 0.75));
        Assert.Equal(2, fx.Bus.MasterNet.SentPackets.OfType<Coordinator.StateSnapshot>().Take(2).Count());
    }

    [Fact]
    public void CrossVariableSkip_SuppressesTriggeredStatelessHEvent()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("G1000", [
            new Definition(shared: true, get: "L:PFD_CDI_Source", set: "(>K:AP_NAV_SELECT_SET)", skp: "H:AS1000_PFD_SOFTKEYS_6"),
            new Definition(shared: true, get: "H:AS1000_PFD_SOFTKEYS_6")
        ]);
        fx.LoadBoth(defs);

        fx.MasterSim.EmitVar("L:PFD_CDI_Source", 1);
        fx.Bus.MasterNet.SentPackets.Clear();

        // Pilot pushes CDI softkey -> LVar changes first (arms skp on H:AS1000_PFD_SOFTKEYS_6), then H: event fires
        fx.MasterSim.EmitVar("L:PFD_CDI_Source", 2);
        fx.MasterSim.EmitVar("H:AS1000_PFD_SOFTKEYS_6", 1);

        var sentNames = fx.Bus.MasterNet.SentPackets.OfType<Coordinator.Update>().Select(u => u.Name).ToArray();
        Assert.Contains("L:PFD_CDI_Source", sentNames);
        Assert.DoesNotContain("H:AS1000_PFD_SOFTKEYS_6", sentNames);
    }

    [Fact]
    public void PeriodicAntiEntropyDigest_DetectsDroppedMasterPacketAndHealsDrift()
    {
        using var fx = new DualPeerFixture(enablePeriodicReconcile: true);
        var defs = Definitions.FromLinks("PMDG_777", [
            new Definition(shared: false, get: "A:FUEL TANK LEFT MAIN LEVEL, Percent Over 100")
        ]);
        fx.LoadBoth(defs);
        fx.Bus.ConnectBoth();

        // Initial synced state
        fx.MasterSim.EmitVar("A:FUEL TANK LEFT MAIN LEVEL", 0.80);
        fx.SlaveSim.EmitVar("A:FUEL TANK LEFT MAIN LEVEL", 0.80);
        fx.SlaveSim.SetCalls.Clear();

        // Simulate UDP packet loss for unreliable master var update
        fx.Bus.DropUnreliable = true;
        fx.MasterSim.EmitVar("A:FUEL TANK LEFT MAIN LEVEL", 0.65);
        Assert.Empty(fx.SlaveSim.SetCalls); // dropped!

        fx.Bus.DropUnreliable = false;

        // Wire SlaveSim.OnSet so Slave's local value updates when healed
        fx.SlaveSim.OnSet = (name, _, values) =>
        {
            if (name == "A:FUEL TANK LEFT MAIN LEVEL")
                fx.SlaveSim.EmitVar(name, values[0]);
        };

        // Advance past quiet window (1s) and reconcile interval (5s) -> Master sends StateDigest
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(5));

        // Slave detected digest mismatch, requested snapshot, and healed fuel to 0.65!
        Assert.Single(fx.SlaveSim.SetCalls);
        Assert.True(StateValueComparer.AreEqual(fx.SlaveSim.SetCalls[0].Values[0], 0.65));

        // Next digest confirms full sync!
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(5));
        Assert.True(fx.SlaveCoord.CurrentSyncStatus.IsInSync);
        Assert.NotNull(fx.SlaveCoord.CurrentSyncStatus.LastSyncedUtc);
    }

    [Fact]
    public void DuplicateGetDefinitions_SendSingleUpdateAndExecuteAllBindingsOnReceive()
    {
        using var fx = new DualPeerFixture();
        var defs = Definitions.FromLinks("G1000", [
            new Definition(shared: true, get: "A:COM TRANSMIT:1, Bool", set: "value ? '0 (>K:PILOT_TRANSMITTER_SET)' : '1 (>K:PILOT_TRANSMITTER_SET)'"),
            new Definition(shared: true, get: "A:COM TRANSMIT:1, Bool", set: "value ? '0 (>K:COPILOT_TRANSMITTER_SET)' : '1 (>K:COPILOT_TRANSMITTER_SET)'")
        ]);
        fx.LoadBoth(defs);

        fx.MasterSim.EmitVar("A:COM TRANSMIT:1", 0);
        fx.SlaveSim.EmitVar("A:COM TRANSMIT:1", 0);
        fx.Bus.MasterNet.SentPackets.Clear();
        fx.SlaveSim.ExecutedExpressions.Clear();

        fx.MasterSim.EmitVar("A:COM TRANSMIT:1", 1);

        // Only ONE Update packet sent (not duplicated!)
        Assert.Single(fx.Bus.MasterNet.SentPackets.OfType<Coordinator.Update>());
        // Both PILOT and COPILOT expressions executed once on Slave!
        Assert.Equal(2, fx.SlaveSim.ExecutedExpressions.Count);
        Assert.Contains("0 (>K:PILOT_TRANSMITTER_SET)", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains("0 (>K:COPILOT_TRANSMITTER_SET)", fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public void PmdgRotorBrakeSwitch_SyncsRepeatedFirstAndSecondOperations_WithoutRetryDoubleToggleOrNoOpEchoTrap()
    {
        using var fx = new DualPeerFixture();
        // Matches real PMDG 777-300ER.yaml momentary/toggle ROTOR_BRAKE definitions
        var defs = Definitions.FromLinks("PMDG 777-300ER", [
            new Definition(
                shared: true,
                get: "L:switch_08_a",
                set: "`${(() => {if (value > 0) return 1 + 800;return '';})()} (>K:ROTOR_BRAKE)`"),
            new Definition(
                shared: true,
                get: "L:switch_09_a",
                set: "901 (>K:ROTOR_BRAKE)")
        ]);
        fx.LoadBoth(defs);

        // Both start at 0
        fx.MasterSim.EmitVar("L:switch_08_a", 0);
        fx.SlaveSim.EmitVar("L:switch_08_a", 0);
        fx.MasterSim.EmitVar("L:switch_09_a", 0);
        fx.SlaveSim.EmitVar("L:switch_09_a", 0);

        var slaveToggleState = 0;
        fx.SlaveSim.OnExecute = expr =>
        {
            if (expr == "901 (>K:ROTOR_BRAKE)")
            {
                slaveToggleState = slaveToggleState == 0 ? 100 : 0;
                fx.SlaveSim.EmitVar("L:switch_09_a", slaveToggleState);
            }
            else if (expr == "801 (>K:ROTOR_BRAKE)")
            {
                // Momentary button: presses to 100 then springs back to 0
                fx.SlaveSim.EmitVar("L:switch_08_a", 100);
            }
        };

        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.MasterSim.ExecutedExpressions.Clear();

        // 1st operation on Host: toggle switch 0 -> 100
        fx.MasterSim.EmitVar("L:switch_09_a", 100);
        Assert.Equal(100, slaveToggleState);
        Assert.Single(fx.SlaveSim.ExecutedExpressions);

        // Advance time past verify delay -> MUST NOT auto-retry ROTOR_BRAKE and toggle back!
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(2));
        Assert.Equal(100, slaveToggleState);
        Assert.Single(fx.SlaveSim.ExecutedExpressions);

        // 2nd operation on Host: toggle switch 100 -> 0 -> MUST sync cleanly!
        fx.MasterSim.EmitVar("L:switch_09_a", 0);
        Assert.Equal(0, slaveToggleState);
        Assert.Equal(2, fx.SlaveSim.ExecutedExpressions.Count);

        // Momentary pushbutton: press (100) then release (0 -> bare "(>K:ROTOR_BRAKE)" no-op)
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.MasterSim.EmitVar("L:switch_08_a", 100);
        Assert.Equal(["801 (>K:ROTOR_BRAKE)"], fx.SlaveSim.ExecutedExpressions);

        // Release to 0 -> must NOT execute bare "(>K:ROTOR_BRAKE)" and must NOT retry!
        fx.MasterSim.EmitVar("L:switch_08_a", 0);
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(1));
        Assert.Equal(["801 (>K:ROTOR_BRAKE)"], fx.SlaveSim.ExecutedExpressions);
        Assert.Equal(0, fx.SlaveCoord.CurrentSyncStatus.FailedConvergences);
    }

    [Fact]
    public void PlainSharedLVar_UsesDirectSimConnectSet_AndJoinSnapshotIsDeduplicated()
    {
        using var fx = new DualPeerFixture(startConnected: false);
        var defs = Definitions.FromLinks("FNX_32X", [
            new Definition(shared: true, get: "L:S_OH_ELEC_BAT1"),
            new Definition(shared: true, get: "L:N_HYD_PRESSURE_BRAKE_ACCU")
        ]);
        fx.LoadBoth(defs);

        fx.MasterSim.EmitVar("L:S_OH_ELEC_BAT1", 1);
        fx.SlaveSim.EmitVar("L:S_OH_ELEC_BAT1", 0);
        fx.MasterSim.EmitVar("L:N_HYD_PRESSURE_BRAKE_ACCU", 2.6);
        fx.SlaveSim.EmitVar("L:N_HYD_PRESSURE_BRAKE_ACCU", 2.5);

        fx.SlaveSim.SetCalls.Clear();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Connect -> Master sends snapshot once (deduplicating OnPeersChanged + Slave's StateSnapshotRequest)
        fx.Bus.ConnectBoth();

        // Plain shared LVars MUST go via direct SimConnect SetCalls, NOT FSC_EXE ExecutedExpressions!
        Assert.Empty(fx.SlaveSim.ExecutedExpressions);
        var batSets = fx.SlaveSim.SetCalls.Where(c => c.Name == "L:S_OH_ELEC_BAT1").ToArray();
        Assert.Single(batSets); // Applied ONCE, not duplicated by double snapshot!
        Assert.True(StateValueComparer.AreEqual(batSets[0].Values[0], 1));

        // Read-only telemetry L:N_* must NOT spam retries!
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(2));
        var hydSets = fx.SlaveSim.SetCalls.Where(c => c.Name == "L:N_HYD_PRESSURE_BRAKE_ACCU").ToArray();
        Assert.Single(hydSets);
    }

    [Fact]
    public void BuiltInA350Profile_LoadsCleanlyWithVerifiedLinks()
    {
        var defs = Definitions.Load("A350");
        Assert.Equal("A350", defs.Name);
        Assert.True(defs.Count >= 600, $"Expected >= 600 links in Definitions/A350.yaml, found {defs.Count}");
        Assert.Contains(defs, d => d.Get == "L:INI_BATTERY_1_SWITCH");
        Assert.Contains(defs, d => d.Get == "L:INI_FCU_ALTITUDE_PUSH_COMMAND");
    }
}
