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

    [Fact]
    public void FenixMsfs2024Fallback_ReadsYokeSimVars_AutoSyncsEnable_DoesNotZeroLockHost_AndWiresCockpitPriorityPb()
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
            Deadzone = 0.05,
            SendInterval = TimeSpan.Zero,
            TimeProvider = time,
            Scheduler = scheduler
        };

        using var masterFbw = new FbwDualControlService(masterSim, bus.MasterNet, masterSwitch, opts);
        using var slaveFbw = new FbwDualControlService(slaveSim, bus.SlaveNet, slaveSwitch, opts);

        masterSim.EmitAircraft("FNX_32X");
        slaveSim.EmitAircraft("FNX_32X");
        bus.ConnectBoth();

        // Host enables FBW Dual-Input -> automatically enables on Slave too!
        masterFbw.SetEnabled(true);
        Assert.True(masterFbw.CurrentStatus.IsEnabled);
        Assert.True(slaveFbw.CurrentStatus.IsEnabled);

        // No masked axis events fired (MSFS 2024 native bindings) and Slave is neutral ->
        // Host MUST NOT spam TransmitAxis(0,0,0) and zero-lock Host's native stick!
        masterSim.TransmittedAxes.Clear();
        slaveFbw.Tick();
        masterFbw.Tick();
        Assert.Empty(masterSim.TransmittedAxes);

        // Now Slave deflects stick via A:YOKE Y POSITION = -0.5 (+0.5 in AXIS_ELEVATOR_SET polarity)
        // while Host deflects A:YOKE Y POSITION = -0.2 (+0.2) -> Dual Input sums to +0.7!
        masterSim.EmitVar(FbwDualControlService.YokePitchSimVar, -0.2);
        slaveSim.EmitVar(FbwDualControlService.YokePitchSimVar, -0.5);

        slaveFbw.Tick();
        masterFbw.Tick();

        Assert.True(masterFbw.CurrentStatus.DualInputActive);
        // With Deadzone=0.05 rescaling: (0.2-0.05)/0.95 + (0.5-0.05)/0.95 = 0.6316
        var elevOut = masterSim.TransmittedAxes.Last(a => a.EventName == FbwDualControlService.ElevatorAxisEvent).Value16k;
        Assert.InRange(AxisSample.From16k(elevOut), 0.62, 0.64);

        // Slave presses Fenix cockpit FO red Sidestick Priority PB (odd counter = pressed) -> PRIORITY RIGHT!
        slaveSim.EmitVar(FbwDualControlService.FenixFoPriorityPb, 1);
        slaveFbw.Tick();
        masterFbw.Tick();
        Assert.Equal(SidestickPriority.FirstOfficer, masterFbw.CurrentStatus.Priority);
        // FO-only with Deadzone=0.05: (0.5-0.05)/0.95 = 0.4737
        var foOnly = masterSim.TransmittedAxes.Last(a => a.EventName == FbwDualControlService.ElevatorAxisEvent).Value16k;
        Assert.InRange(AxisSample.From16k(foOnly), 0.46, 0.48);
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
                CircuitBreakers = ["L:E_CB_49VU_A01", "L:E_CB_49VU_B02", "L:E_CB_49VU_F06"],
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

        // Exact MSFS 2024 SimObject name "FNX_32X" must activate FenixA320SyncService
        Assert.True(FenixA320Vars.DefaultCircuitBreakers.Length >= 300);
        Assert.Contains("L:E_CB_49VU_A01", FenixA320Vars.DefaultCircuitBreakers);

        fx.MasterSim.EmitAircraft("FNX_32X");
        fx.SlaveSim.EmitAircraft("FNX_32X");
        Assert.True(fx.MasterFenix.CurrentStatus.IsFenixActive);

        // Baseline: all breakers pushed in (0) -> zero traffic
        fx.MasterSim.EmitVar("L:E_CB_49VU_A01", 0);
        fx.MasterSim.EmitVar("L:E_CB_49VU_B02", 0);
        fx.MasterSim.EmitVar("L:E_CB_49VU_F06", 0);
        fx.SlaveSim.EmitVar("L:E_CB_49VU_A01", 0);
        fx.SlaveSim.EmitVar("L:E_CB_49VU_B02", 0);
        fx.SlaveSim.EmitVar("L:E_CB_49VU_F06", 0);

        // Master pulls A01 before Slave connects
        fx.MasterSim.EmitVar("L:E_CB_49VU_A01", 1);
        fx.SlaveSim.SetCalls.Clear();

        // Connect -> Master sends sparse breaker snapshot; Slave ONLY pulls A01 via direct SetLVar
        fx.Bus.ConnectBoth();
        Assert.Single(fx.SlaveSim.SetCalls);
        Assert.Equal("L:E_CB_49VU_A01", fx.SlaveSim.SetCalls[0].Name);
        Assert.True(StateValueComparer.AreEqual(fx.SlaveSim.SetCalls[0].Values[0], 1));

        // Simulate Slave sim reflecting A01=1 -> echo suppressed (Master must NOT receive duplicate write)
        fx.MasterSim.SetCalls.Clear();
        fx.SlaveSim.EmitVar("L:E_CB_49VU_A01", 1);
        Assert.Empty(fx.MasterSim.SetCalls);
        Assert.Equal(1, fx.SlaveFenix.CurrentStatus.PulledBreakerCount);

        // Slave pulls B02 -> syncs bidirectionally to Master via direct SetLVar!
        fx.SlaveSim.EmitVar("L:E_CB_49VU_B02", 1);
        Assert.Single(fx.MasterSim.SetCalls);
        Assert.Equal("L:E_CB_49VU_B02", fx.MasterSim.SetCalls[0].Name);
        Assert.True(StateValueComparer.AreEqual(fx.MasterSim.SetCalls[0].Values[0], 1));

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
