namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using FsCopilot.Simulation.Fbw;
using FsCopilot.Simulation.Fenix;
using Xunit;

public class DualInputMixerTests
{
    [Fact]
    public void NormalDualInput_AppliesDeadzone_SumsAndClamps_AndTriggersDualInputAlert()
    {
        var time = new FakeTimeProvider();
        var mixer = new DualInputMixer(new FbwDualInputOptions
        {
            Deadzone = 0.05,
            DualInputCalloutInterval = TimeSpan.FromSeconds(5),
            TimeProvider = time
        });

        var now = time.GetUtcNow();

        // Small resting jitter inside deadzone -> 0 output, NO dual input alert
        var jitter = mixer.Mix(
            new AxisSample(0.03, -0.02, 0.01, false),
            new AxisSample(-0.04, 0.04, 0.0, false),
            now,
            PilotSeat.FirstOfficer);
        Assert.Equal(0.0, jitter.EffectivePitch);
        Assert.Equal(0.0, jitter.EffectiveRoll);
        Assert.False(jitter.DualInputActive);
        Assert.Equal(FbwAudioAlert.None, jitter.Alert);

        // Both pilots deflect simultaneously -> algebraic sum clamped to [-1, +1] + DUAL INPUT alert
        var both = mixer.Mix(
            new AxisSample(0.6, 0.8, 0.0, false),
            new AxisSample(0.6, -0.3, 0.0, false),
            now,
            PilotSeat.FirstOfficer);
        Assert.True(both.DualInputActive);
        Assert.Equal(1.0, both.EffectivePitch, precision: 3); // clamped!
        Assert.Equal(FbwAudioAlert.DualInput, both.Alert);

        // 1 second later -> still dual input, callout suppressed until 5s cadence
        time.Advance(TimeSpan.FromSeconds(1));
        var stillDual = mixer.Mix(
            new AxisSample(0.4, 0.0, 0.0, false),
            new AxisSample(0.4, 0.0, 0.0, false),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.True(stillDual.DualInputActive);
        Assert.Equal(FbwAudioAlert.None, stillDual.Alert);

        // At +5s -> repeats DUAL INPUT alert
        time.Advance(TimeSpan.FromSeconds(4));
        var repeat = mixer.Mix(
            new AxisSample(0.4, 0.0, 0.0, false),
            new AxisSample(0.4, 0.0, 0.0, false),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.Equal(FbwAudioAlert.DualInput, repeat.Alert);
    }

    [Fact]
    public void PriorityTakeoverPb_LastPressedWins_LatchesAt40s_AndTimeoutFailsafeZerosRemote()
    {
        var time = new FakeTimeProvider();
        var mixer = new DualInputMixer(new FbwDualInputOptions
        {
            Deadzone = 0.0,
            LatchDuration = TimeSpan.FromSeconds(40),
            RemoteInputTimeout = TimeSpan.FromMilliseconds(300),
            TimeProvider = time
        });

        // FO presses Priority PB -> PRIORITY RIGHT, Captain input ignored
        var foTake = mixer.Mix(
            new AxisSample(0.9, 0.0, 0.0, false),
            new AxisSample(-0.5, 0.0, 0.0, true),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.Equal(SidestickPriority.FirstOfficer, foTake.Priority);
        Assert.False(foTake.PriorityLatched);
        Assert.False(foTake.DualInputActive);
        Assert.Equal(-0.5, foTake.EffectivePitch, precision: 4);
        Assert.Equal(FbwAudioAlert.PriorityRight, foTake.Alert);

        // FO releases before 40s -> back to Dual Input
        time.Advance(TimeSpan.FromSeconds(5));
        var foRelease = mixer.Mix(
            new AxisSample(0.5, 0.0, 0.0, false),
            new AxisSample(0.2, 0.0, 0.0, false),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.Equal(SidestickPriority.None, foRelease.Priority);
        Assert.True(foRelease.DualInputActive);
        Assert.Equal(0.7, foRelease.EffectivePitch, precision: 4);

        // Captain presses & holds for 40s -> latched!
        var cptPress = mixer.Mix(
            new AxisSample(0.3, 0.0, 0.0, true),
            new AxisSample(-0.8, 0.0, 0.0, false),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.Equal(SidestickPriority.Captain, cptPress.Priority);
        Assert.Equal(FbwAudioAlert.PriorityLeft, cptPress.Alert);

        time.Advance(TimeSpan.FromSeconds(40));
        var cptLatched = mixer.Mix(
            new AxisSample(0.3, 0.0, 0.0, true),
            new AxisSample(-0.8, 0.0, 0.0, false),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.True(cptLatched.PriorityLatched);

        // Captain releases PB -> stays latched to Captain!
        time.Advance(TimeSpan.FromSeconds(1));
        var staysLatched = mixer.Mix(
            new AxisSample(0.25, 0.0, 0.0, false),
            new AxisSample(-0.9, 0.0, 0.0, false),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.Equal(SidestickPriority.Captain, staysLatched.Priority);
        Assert.True(staysLatched.PriorityLatched);
        Assert.Equal(0.25, staysLatched.EffectivePitch, precision: 4);

        // FO presses PB -> last-pressed wins!
        var foOverride = mixer.Mix(
            new AxisSample(0.25, 0.0, 0.0, false),
            new AxisSample(-0.6, 0.0, 0.0, true),
            time.GetUtcNow(),
            PilotSeat.FirstOfficer);
        Assert.Equal(SidestickPriority.FirstOfficer, foOverride.Priority);
        Assert.Equal(FbwAudioAlert.PriorityRight, foOverride.Alert);

        // Remote FO disconnects (>300ms timeout) -> remote zeroed & FO priority safely released!
        var lastFoSeen = time.GetUtcNow();
        time.Advance(TimeSpan.FromMilliseconds(350));
        var failsafe = mixer.Mix(
            new AxisSample(0.2, 0.0, 0.0, false),
            new AxisSample(-1.0, -1.0, -1.0, true),
            lastFoSeen,
            PilotSeat.FirstOfficer);
        Assert.True(failsafe.RemoteTimedOut);
        Assert.Equal(SidestickPriority.None, failsafe.Priority);
        Assert.Equal(0.2, failsafe.EffectivePitch, precision: 4);
    }
}

public class FbwDualControlServiceTests
{
    [Fact]
    public void NetworkedDualInput_MixesBothSticksOnHost_AndTransfersPhysicsOnFoPriorityLatch()
    {
        var time = new FakeTimeProvider();
        var scheduler = new ManualScheduler(time);
        var bus = new InMemoryNetworkBus(startConnected: false);
        var masterSim = new FakeSimClient();
        var slaveSim = new FakeSimClient();

        using var masterSwitch = new MasterSwitch(masterSim, bus.MasterNet);
        using var slaveSwitch = new MasterSwitch(slaveSim, bus.SlaveNet);
        slaveSwitch.Join();

        var opts = new FbwDualInputOptions
        {
            Deadzone = 0.0,
            SendInterval = TimeSpan.Zero, // manual Tick() in test
            LatchDuration = TimeSpan.FromSeconds(40),
            AutoTransferPhysicsOnPriorityLatch = true,
            TimeProvider = time,
            Scheduler = scheduler
        };

        using var masterFbw = new FbwDualControlService(masterSim, bus.MasterNet, masterSwitch, opts);
        using var slaveFbw = new FbwDualControlService(slaveSim, bus.SlaveNet, slaveSwitch, opts);

        masterSim.EmitAircraft("inibuilds-aircraft-a350-900");
        slaveSim.EmitAircraft("inibuilds-aircraft-a350-900");
        Assert.True(masterFbw.CurrentStatus.IsSupportedAircraft);

        bus.ConnectBoth();
        masterFbw.SetEnabled(true);
        slaveFbw.SetEnabled(true);

        // Captain pulls +0.4 pitch, FO pulls +0.3 pitch
        masterSim.EmitMaskedAxis(FbwDualControlService.ElevatorAxisEvent, AxisSample.To16k(0.4));
        slaveSim.EmitMaskedAxis(FbwDualControlService.ElevatorAxisEvent, AxisSample.To16k(0.3));

        slaveFbw.Tick(); // sends FO input packet to Master
        masterSim.TransmittedAxes.Clear();
        masterFbw.Tick(); // mixes 0.4 + 0.3 = 0.7 and broadcasts DualInput state

        var elevOut = masterSim.TransmittedAxes.Last(a => a.EventName == FbwDualControlService.ElevatorAxisEvent).Value16k;
        Assert.InRange(AxisSample.From16k(elevOut), 0.69, 0.71);
        Assert.True(masterFbw.CurrentStatus.DualInputActive);
        Assert.True(slaveFbw.CurrentStatus.DualInputActive);

        // FO presses and holds Priority PB for 40s -> latches PRIORITY RIGHT & automatically takes physics hosting!
        slaveFbw.SetLocalPriorityButton(true); // sends PriorityDown = true
        masterFbw.Tick();
        Assert.Equal(SidestickPriority.FirstOfficer, masterFbw.CurrentStatus.Priority);

        time.Advance(TimeSpan.FromSeconds(40));
        slaveFbw.Tick();
        masterFbw.Tick();

        Assert.True(slaveSwitch.IsMaster);
        Assert.False(masterSwitch.IsMaster);
    }
}

public class FenixA320SyncServiceTests
{
    private sealed class DualFenixFixture : IDisposable
    {
        public FakeTimeProvider Time { get; } = new();
        public ManualScheduler Scheduler { get; }
        public InMemoryNetworkBus Bus { get; }
        public FakeSimClient MasterSim { get; } = new();
        public FakeSimClient SlaveSim { get; } = new();
        public MasterSwitch MasterSwitch { get; }
        public MasterSwitch SlaveSwitch { get; }
        public FenixA320SyncService MasterFenix { get; }
        public FenixA320SyncService SlaveFenix { get; }

        public DualFenixFixture()
        {
            Bus = new(startConnected: false);
            Scheduler = new(Time);
            MasterSwitch = new(MasterSim, Bus.MasterNet);
            SlaveSwitch = new(SlaveSim, Bus.SlaveNet);
            SlaveSwitch.Join();

            var opts = new FenixA320SyncOptions
            {
                FcuDigestDebounce = TimeSpan.FromMilliseconds(150),
                CircuitBreakers = ["L:S_OH_CB_ELAC1", "L:S_OH_CB_FMGC1", "L:S_OH_CB_ADIRU1"],
                TimeProvider = Time,
                Scheduler = Scheduler
            };

            MasterFenix = new(MasterSim, Bus.MasterNet, MasterSwitch, opts);
            SlaveFenix = new(SlaveSim, Bus.SlaveNet, SlaveSwitch, opts);
        }

        public void Dispose()
        {
            MasterFenix.Dispose();
            SlaveFenix.Dispose();
            MasterSwitch.Dispose();
            SlaveSwitch.Dispose();
        }
    }

    [Fact]
    public void FenixSync_VerifiesFcuModes_AndSyncsCircuitBreakersBidirectionallyWithSparseJoinSnapshot()
    {
        using var fx = new DualFenixFixture();

        fx.MasterSim.EmitAircraft("FNX_320_CFM");
        fx.SlaveSim.EmitAircraft("FNX_320_CFM");
        Assert.True(fx.MasterFenix.CurrentStatus.IsFenixActive);

        // Baseline: all breakers pushed in (0) -> zero traffic
        fx.MasterSim.EmitVar("L:S_OH_CB_ELAC1", 0);
        fx.MasterSim.EmitVar("L:S_OH_CB_FMGC1", 0);
        fx.MasterSim.EmitVar("L:S_OH_CB_ADIRU1", 0);
        fx.SlaveSim.EmitVar("L:S_OH_CB_ELAC1", 0);
        fx.SlaveSim.EmitVar("L:S_OH_CB_FMGC1", 0);
        fx.SlaveSim.EmitVar("L:S_OH_CB_ADIRU1", 0);

        // Master pulls ELAC1 before Slave connects
        fx.MasterSim.EmitVar("L:S_OH_CB_ELAC1", 1);
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Connect -> Master sends sparse breaker snapshot; Slave ONLY pulls ELAC1 (skips FMGC1 & ADIRU1 which are already 0!)
        fx.Bus.ConnectBoth();
        Assert.Equal(["1 (>L:S_OH_CB_ELAC1)"], fx.SlaveSim.ExecutedExpressions);

        // Simulate Slave sim reflecting ELAC1=1 -> echo suppressed (Master must NOT receive duplicate write)
        fx.MasterSim.ExecutedExpressions.Clear();
        fx.SlaveSim.EmitVar("L:S_OH_CB_ELAC1", 1);
        Assert.Empty(fx.MasterSim.ExecutedExpressions);
        Assert.Equal(1, fx.SlaveFenix.CurrentStatus.PulledBreakerCount);

        // Slave pulls FMGC1 -> syncs bidirectionally to Master!
        fx.SlaveSim.EmitVar("L:S_OH_CB_FMGC1", 1);
        Assert.Equal(["1 (>L:S_OH_CB_FMGC1)"], fx.MasterSim.ExecutedExpressions);

        // FCU Managed/Selected verification
        fx.MasterSim.EmitVar(FenixA320Vars.HeadingManaged, 1);
        fx.SlaveSim.EmitVar(FenixA320Vars.HeadingManaged, 0);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(200));

        Assert.False(fx.SlaveFenix.CurrentStatus.FcuInSync);
        Assert.Contains("HDG mode mismatch", fx.SlaveFenix.CurrentStatus.MismatchSummary);

        fx.SlaveSim.EmitVar(FenixA320Vars.HeadingManaged, 1);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(200));

        Assert.True(fx.SlaveFenix.CurrentStatus.FcuInSync);
        Assert.Null(fx.SlaveFenix.CurrentStatus.MismatchSummary);
    }
}
