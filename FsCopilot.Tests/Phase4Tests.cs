namespace FsCopilot.Tests;

using FsCopilot.Network;
using FsCopilot.Simulation;
using FsCopilot.Simulation.IniBuilds;
using FsCopilot.Simulation.Pmdg;
using Xunit;

public class PmdgOptionsManagerTests : IDisposable
{
    private readonly string _tempRoot;

    public PmdgOptionsManagerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"fsc_pmdg_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void DiscoverAndToggle_PreservesExistingSectionsAndTogglesAllVariants()
    {
        var work77W = Path.Combine(_tempRoot, "pmdg-aircraft-77w", "work");
        var work77F = Path.Combine(_tempRoot, "pmdg-aircraft-77f", "work");
        Directory.CreateDirectory(work77W);
        Directory.CreateDirectory(work77F);

        var ini77W = Path.Combine(work77W, "777_Options.ini");
        File.WriteAllText(ini77W, """
            [IRS]
            IRS_QuickAlign=1

            [SDK]
            CustomKey=42
            EnableDataBroadcast=0

            [Sound]
            MasterVolume=80
            """);

        // 77F work directory exists without 777_Options.ini yet
        var mgr = new PmdgOptionsManager([_tempRoot]);

        var initial = mgr.GetStatus();
        Assert.Equal(2, initial.FoundCount);
        Assert.Equal(0, initial.EnabledCount);
        Assert.False(initial.AllEnabled);

        // Enable all -> updates existing [SDK] in 77W and creates 77F ini
        var enabled = mgr.SetAllBroadcastFlags(true);
        Assert.Equal(2, enabled.FoundCount);
        Assert.Equal(2, enabled.EnabledCount);
        Assert.True(enabled.AllEnabled);

        var content77W = File.ReadAllText(ini77W);
        Assert.Contains("IRS_QuickAlign=1", content77W);
        Assert.Contains("CustomKey=42", content77W);
        Assert.Contains("MasterVolume=80", content77W);
        Assert.Contains("EnableDataBroadcast=1", content77W);
        Assert.Contains("EnableCDUBroadcast.0=1", content77W);
        Assert.Contains("EnableCDUBroadcast.1=1", content77W);
        Assert.Contains("EnableCDUBroadcast.2=1", content77W);

        // Disable all -> flips to 0 while keeping unrelated settings intact
        var disabled = mgr.SetAllBroadcastFlags(false);
        Assert.Equal(2, disabled.FoundCount);
        Assert.Equal(0, disabled.EnabledCount);
        Assert.False(disabled.AllEnabled);

        var contentAfterDisable = File.ReadAllText(ini77W);
        Assert.Contains("CustomKey=42", contentAfterDisable);
        Assert.Contains("EnableDataBroadcast=0", contentAfterDisable);
        Assert.Contains("EnableCDUBroadcast.0=0", contentAfterDisable);
    }

    [Fact]
    public void CodecsSchema_StaysFixed64HexCharsRegardlessOfRegisteredPacketCount()
    {
        var codecs1 = new Codecs()
            .Add<PeerTags, PeerTags.Codec>()
            .Add<Physics, Physics.Codec>()
            .Add<Surfaces, Surfaces.Codec>()
            .Add<Coordinator.Update, Coordinator.Update.Codec>()
            .Add<Coordinator.StateSnapshotRequest, Coordinator.StateSnapshotRequest.Codec>()
            .Add<Coordinator.StateSnapshot, Coordinator.StateSnapshot.Codec>()
            .Add<Coordinator.StateDigest, Coordinator.StateDigest.Codec>();

        var codecs2 = new Codecs()
            .Add<PeerTags, PeerTags.Codec>()
            .Add<Physics, Physics.Codec>()
            .Add<Surfaces, Surfaces.Codec>()
            .Add<Coordinator.Update, Coordinator.Update.Codec>()
            .Add<Coordinator.StateSnapshotRequest, Coordinator.StateSnapshotRequest.Codec>()
            .Add<Coordinator.StateSnapshot, Coordinator.StateSnapshot.Codec>()
            .Add<Coordinator.StateDigest, Coordinator.StateDigest.Codec>();

        var codecsDifferent = new Codecs()
            .Add<PeerTags, PeerTags.Codec>()
            .Add<Physics, Physics.Codec>();

        Assert.Equal(64, codecs1.Schema.Length);
        Assert.Equal(codecs1.Schema, codecs2.Schema);
        Assert.NotEqual(codecs1.Schema, codecsDifferent.Schema);
    }
}

public class IniA350SyncServiceTests
{
    private sealed class DualA350Fixture : IDisposable
    {
        public FakeTimeProvider Time { get; } = new();
        public ManualScheduler Scheduler { get; }
        public InMemoryNetworkBus Bus { get; }
        public FakeSimClient MasterSim { get; } = new();
        public FakeSimClient SlaveSim { get; } = new();
        public MasterSwitch MasterSwitch { get; }
        public MasterSwitch SlaveSwitch { get; }
        public IniA350SyncService MasterA350 { get; }
        public IniA350SyncService SlaveA350 { get; }

        public DualA350Fixture(string? slaveOpenEcamClExpr = null)
        {
            Bus = new(startConnected: false);
            Scheduler = new(Time);
            MasterSwitch = new(MasterSim, Bus.MasterNet);
            SlaveSwitch = new(SlaveSim, Bus.SlaveNet);
            SlaveSwitch.Join();

            var opts = new IniA350SyncOptions
            {
                FcuDigestDebounce = TimeSpan.FromMilliseconds(150),
                SlaveOpenEcamChecklistExpression = slaveOpenEcamClExpr,
                Scheduler = Scheduler
            };

            MasterA350 = new(MasterSim, Bus.MasterNet, MasterSwitch, opts);
            SlaveA350 = new(SlaveSim, Bus.SlaveNet, SlaveSwitch, opts);
        }

        public void Dispose()
        {
            MasterA350.Dispose();
            SlaveA350.Dispose();
            MasterSwitch.Dispose();
            SlaveSwitch.Dispose();
        }
    }

    [Fact]
    public void IniA350Sync_DetectsFcuManagedSelectedAndTargetMismatches()
    {
        using var fx = new DualA350Fixture();

        // Non-A350 stays inactive
        fx.MasterSim.EmitAircraft("PMDG_777_300ER");
        Assert.False(fx.MasterA350.CurrentStatus.IsA350Active);

        // Load iniBuilds A350 (exact MSFS 2024 SimObject name "A350") on both and connect
        fx.MasterSim.EmitAircraft("A350");
        fx.SlaveSim.EmitAircraft("A350");
        fx.Bus.ConnectBoth();

        Assert.True(fx.MasterA350.CurrentStatus.IsA350Active);
        Assert.True(fx.SlaveA350.CurrentStatus.IsA350Active);

        // Master sets SPD Managed = 1, ALT = 12000; Slave has SPD Managed = 0, ALT = 10000
        fx.MasterSim.EmitVar(IniA350Vars.AirspeedManaged, 1);
        fx.MasterSim.EmitVar(IniA350Vars.FcuSelectedAltitude, 12000);
        fx.SlaveSim.EmitVar(IniA350Vars.AirspeedManaged, 0);
        fx.SlaveSim.EmitVar(IniA350Vars.FcuSelectedAltitude, 10000);

        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(200));

        Assert.False(fx.SlaveA350.CurrentStatus.FcuInSync);
        Assert.Contains("SPD mode mismatch", fx.SlaveA350.CurrentStatus.MismatchSummary);

        // Slave matches SPD Managed, still mismatches ALT -> reports ALT target mismatch
        fx.SlaveSim.EmitVar(IniA350Vars.AirspeedManaged, 1);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(200));

        Assert.False(fx.SlaveA350.CurrentStatus.FcuInSync);
        Assert.Contains("ALT target mismatch", fx.SlaveA350.CurrentStatus.MismatchSummary);

        // Slave matches ALT -> Verified In Sync!
        fx.SlaveSim.EmitVar(IniA350Vars.FcuSelectedAltitude, 12000);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(200));

        Assert.True(fx.SlaveA350.CurrentStatus.FcuInSync);
        Assert.Null(fx.SlaveA350.CurrentStatus.MismatchSummary);
    }

    [Fact]
    public void IniA350Sync_TracksEcamChecklistAndAppliesRestoresSlaveOisGuards()
    {
        const string openClExpr = "1 (>L:INI_ECAM_CL_OPEN)";
        using var fx = new DualA350Fixture(slaveOpenEcamClExpr: openClExpr);

        fx.MasterSim.EmitAircraft("inibuilds-aircraft-a350-1000");
        fx.SlaveSim.EmitAircraft("inibuilds-aircraft-a350-1000");

        // Slave had OIS auto-GSX enabled before joining
        fx.SlaveSim.EmitVar(IniA350Vars.OisAutoGsxBoarding, 1);
        fx.SlaveSim.EmitVar(IniA350Vars.OisAutoGsxRefuel, 1);
        fx.SlaveSim.EmitVar(IniA350Vars.OisAutoGsxCatering, 1);
        fx.SlaveSim.SetCalls.Clear();

        // Connect -> Slave OIS auto-GSX guards disabled via direct SetLVar
        fx.Bus.ConnectBoth();
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == IniA350Vars.OisAutoGsxBoarding && StateValueComparer.AreEqual(c.Values[0], 0));
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == IniA350Vars.OisAutoGsxRefuel && StateValueComparer.AreEqual(c.Values[0], 0));
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == IniA350Vars.OisAutoGsxCatering && StateValueComparer.AreEqual(c.Values[0], 0));

        // Master opens ECAM Checklist while Slave has it closed -> mismatch + alignment triggered
        fx.MasterSim.EmitVar(IniA350Vars.EcamChecklistOpen, 0);
        fx.SlaveSim.EmitVar(IniA350Vars.EcamChecklistOpen, 0);
        fx.SlaveSim.ExecutedExpressions.Clear();

        fx.MasterSim.EmitVar(IniA350Vars.EcamChecklistOpen, 1);
        Assert.False(fx.SlaveA350.CurrentStatus.EcamInSync);
        Assert.Contains("ECAM Checklist open on Master", fx.SlaveA350.CurrentStatus.MismatchSummary);
        Assert.Contains(openClExpr, fx.SlaveSim.ExecutedExpressions);

        fx.SlaveSim.EmitVar(IniA350Vars.EcamChecklistOpen, 1);
        Assert.True(fx.SlaveA350.CurrentStatus.EcamInSync);

        // Disconnect -> Slave OIS auto-GSX settings restored!
        fx.SlaveSim.SetCalls.Clear();
        fx.Bus.DisconnectBoth();
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == IniA350Vars.OisAutoGsxBoarding && StateValueComparer.AreEqual(c.Values[0], 1));
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == IniA350Vars.OisAutoGsxRefuel && StateValueComparer.AreEqual(c.Values[0], 1));
        Assert.Contains(fx.SlaveSim.SetCalls, c => c.Name == IniA350Vars.OisAutoGsxCatering && StateValueComparer.AreEqual(c.Values[0], 1));
    }
}
