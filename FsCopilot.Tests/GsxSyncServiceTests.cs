namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using FsCopilot.Simulation.Gsx;
using Xunit;

public class GsxSyncServiceTests
{
    private sealed class DualGsxFixture : IDisposable
    {
        public FakeTimeProvider Time { get; } = new();
        public ManualScheduler Scheduler { get; }
        public InMemoryNetworkBus Bus { get; }
        public FakeSimClient MasterSim { get; } = new();
        public FakeSimClient SlaveSim { get; } = new();
        public MasterSwitch MasterSwitch { get; }
        public MasterSwitch SlaveSwitch { get; }
        public GsxSyncService MasterGsx { get; }
        public GsxSyncService SlaveGsx { get; }

        public DualGsxFixture(bool allowSlavePushback = false, bool startConnected = false)
        {
            Bus = new(startConnected);
            Scheduler = new(Time);
            MasterSwitch = new(MasterSim, Bus.MasterNet);
            SlaveSwitch = new(SlaveSim, Bus.SlaveNet);
            SlaveSwitch.Join();

            var opts = new GsxSyncOptions
            {
                AllowSlavePushback = allowSlavePushback,
                MenuOpenDelay = TimeSpan.FromMilliseconds(300),
                CommandSpacing = TimeSpan.FromMilliseconds(400),
                MenuToServiceCorrelationWindow = TimeSpan.FromMilliseconds(1500),
                CapabilitiesDebounce = TimeSpan.Zero,
                TimeProvider = Time,
                Scheduler = Scheduler
            };

            MasterGsx = new(MasterSim, Bus.MasterNet, MasterSwitch, "MASTER", opts);
            SlaveGsx = new(SlaveSim, Bus.SlaveNet, SlaveSwitch, "SLAVE", opts);
        }

        public void EnableGsxOnBoth(int major = 3, int minor = 2, int build = 1)
        {
            MasterSim.EmitVar(GsxVars.VersionMajor, major);
            MasterSim.EmitVar(GsxVars.VersionMinor, minor);
            MasterSim.EmitVar(GsxVars.VersionBuild, build);
            MasterSim.EmitVar(GsxVars.CouatlStarted, 1);

            SlaveSim.EmitVar(GsxVars.VersionMajor, major);
            SlaveSim.EmitVar(GsxVars.VersionMinor, minor);
            SlaveSim.EmitVar(GsxVars.VersionBuild, build);
            SlaveSim.EmitVar(GsxVars.CouatlStarted, 1);
        }

        public void Dispose()
        {
            MasterGsx.Dispose();
            SlaveGsx.Dispose();
            MasterSwitch.Dispose();
            SlaveSwitch.Dispose();
        }
    }

    [Fact]
    public void CapabilityHandshake_ActivatesOnlyWhenBothPeersHaveGsx_AndDetectsVersionMismatch()
    {
        using var fx = new DualGsxFixture(startConnected: false);

        // Only Master has GSX -> must stay inactive
        fx.MasterSim.EmitVar(GsxVars.VersionMajor, 3);
        fx.MasterSim.EmitVar(GsxVars.VersionMinor, 2);
        fx.MasterSim.EmitVar(GsxVars.VersionBuild, 0);
        fx.MasterSim.EmitVar(GsxVars.CouatlStarted, 1);
        fx.Bus.ConnectBoth();

        Assert.True(fx.MasterGsx.CurrentStatus.LocalAvailable);
        Assert.False(fx.MasterGsx.CurrentStatus.IsActive);
        Assert.False(fx.SlaveGsx.CurrentStatus.IsActive);

        // Master starts boarding while Slave has no GSX -> nothing sent to Slave
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", 1);
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", 4);
        Assert.Empty(fx.SlaveSim.ExecutedExpressions);

        // Now Slave starts Couatl with a different version (3.1.5) -> paused pending manual approval!
        fx.SlaveSim.EmitVar(GsxVars.VersionMajor, 3);
        fx.SlaveSim.EmitVar(GsxVars.VersionMinor, 1);
        fx.SlaveSim.EmitVar(GsxVars.VersionBuild, 5);
        fx.SlaveSim.EmitVar(GsxVars.CouatlStarted, 1);

        Assert.True(fx.MasterGsx.CurrentStatus.VersionMismatch);
        Assert.True(fx.SlaveGsx.CurrentStatus.VersionMismatch);
        Assert.True(fx.MasterGsx.CurrentStatus.RequiresVersionApproval);
        Assert.True(fx.SlaveGsx.CurrentStatus.RequiresVersionApproval);
        Assert.False(fx.MasterGsx.CurrentStatus.IsActive);
        Assert.False(fx.SlaveGsx.CurrentStatus.IsActive);

        // Boarding trigger while mismatch is NOT accepted -> still blocked!
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", 1);
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", 4);
        Assert.Empty(fx.SlaveSim.ExecutedExpressions);

        // Both pilots manually accept potential mismatch issues -> GSX sync activates!
        fx.MasterGsx.AcceptVersionMismatch();
        fx.SlaveGsx.AcceptVersionMismatch();

        Assert.True(fx.MasterGsx.CurrentStatus.IsActive);
        Assert.True(fx.SlaveGsx.CurrentStatus.IsActive);
        Assert.True(fx.MasterGsx.CurrentStatus.VersionMismatchAccepted);
        Assert.False(fx.MasterGsx.CurrentStatus.RequiresVersionApproval);

        // Decline revokes activation again
        fx.SlaveGsx.DeclineVersionMismatch();
        Assert.False(fx.SlaveGsx.CurrentStatus.IsActive);
        Assert.True(fx.SlaveGsx.CurrentStatus.RequiresVersionApproval);

        // Recheck after Slave updates to matching version 3.2.0 -> activates automatically without warning
        fx.SlaveSim.EmitVar(GsxVars.VersionMinor, 2);
        fx.SlaveSim.EmitVar(GsxVars.VersionBuild, 0);
        fx.MasterGsx.RecheckVersion();

        Assert.False(fx.MasterGsx.CurrentStatus.VersionMismatch);
        Assert.False(fx.SlaveGsx.CurrentStatus.VersionMismatch);
        Assert.True(fx.MasterGsx.CurrentStatus.IsActive);
        Assert.True(fx.SlaveGsx.CurrentStatus.IsActive);
    }

    [Fact]
    public void SlaveConflictGuards_AppliedOnActivation_AndRestoredOnDisconnectOrTakeControl()
    {
        using var fx = new DualGsxFixture(allowSlavePushback: false, startConnected: false);

        // Slave initially had automation enabled locally
        fx.SlaveSim.EmitVar(GsxVars.AutomationFuel, 1);
        fx.SlaveSim.EmitVar(GsxVars.AutomationPayload, 1);
        fx.SlaveSim.EmitVar(GsxVars.AutomationDoors, 1);
        fx.SlaveSim.EmitVar(GsxVars.SettingsProgressRefuel, 1);
        fx.SlaveSim.EmitVar(GsxVars.SettingsPushbackFullFreeze, 1);

        fx.EnableGsxOnBoth();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Connect -> GSX becomes active -> Slave disables local conflicting automation
        fx.Bus.ConnectBoth();

        Assert.Contains($"0 (>{GsxVars.AutomationFuel})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"0 (>{GsxVars.AutomationPayload})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"0 (>{GsxVars.AutomationDoors})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"0 (>{GsxVars.SettingsProgressRefuel})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"0 (>{GsxVars.SettingsPushbackFullFreeze})", fx.SlaveSim.ExecutedExpressions);

        // Disconnect -> original Slave automation settings restored!
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.Bus.DisconnectBoth();

        Assert.Contains($"1 (>{GsxVars.AutomationFuel})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"1 (>{GsxVars.AutomationPayload})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"1 (>{GsxVars.AutomationDoors})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"1 (>{GsxVars.SettingsProgressRefuel})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"1 (>{GsxVars.SettingsPushbackFullFreeze})", fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public void ServiceTransition_TriggersSlaveViaMenu_AndSkipsIfSlaveAlreadyActive()
    {
        using var fx = new DualGsxFixture(startConnected: false);
        fx.EnableGsxOnBoth();
        fx.Bus.ConnectBoth();

        // Seed initial Callable states
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", (int)GsxServiceState.Callable);
        fx.MasterSim.EmitVar("L:FSDT_GSX_CATERING_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_CATERING_STATE", (int)GsxServiceState.Performing); // already active on Slave!
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Host triggers Boarding (e.g. from aircraft EFB) -> Slave opens menu and selects slot 3
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", (int)GsxServiceState.Requested);

        Assert.Single(fx.SlaveSim.ExecutedExpressions);
        Assert.Equal($"1 (>{GsxVars.MenuOpen})", fx.SlaveSim.ExecutedExpressions[0]);

        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(300));
        Assert.Equal(2, fx.SlaveSim.ExecutedExpressions.Count);
        Assert.Equal($"3 (>{GsxVars.MenuChoice})", fx.SlaveSim.ExecutedExpressions[1]);

        // Host triggers Catering, but Slave is ALREADY Performing -> skipped!
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.MasterSim.EmitVar("L:FSDT_GSX_CATERING_STATE", (int)GsxServiceState.Requested);
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(1));
        Assert.Empty(fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public void PushbackGuard_BlocksSlavePushbackByDefault_AndAllowsWhenOptedIn()
    {
        // Default: AllowSlavePushback = false
        using (var fxSafe = new DualGsxFixture(allowSlavePushback: false, startConnected: false))
        {
            fxSafe.EnableGsxOnBoth();
            fxSafe.Bus.ConnectBoth();
            fxSafe.MasterSim.EmitVar("L:FSDT_GSX_DEPARTURE_STATE", (int)GsxServiceState.Callable);
            fxSafe.SlaveSim.EmitVar("L:FSDT_GSX_DEPARTURE_STATE", (int)GsxServiceState.Callable);
            fxSafe.SlaveSim.ExecutedExpressions.Clear();

            fxSafe.MasterSim.EmitVar("L:FSDT_GSX_DEPARTURE_STATE", (int)GsxServiceState.Requested);
            fxSafe.Scheduler.AdvanceBy(TimeSpan.FromSeconds(1));

            Assert.Empty(fxSafe.SlaveSim.ExecutedExpressions);
        }

        // Opt-in: AllowSlavePushback = true
        using (var fxAllow = new DualGsxFixture(allowSlavePushback: true, startConnected: false))
        {
            fxAllow.EnableGsxOnBoth();
            fxAllow.Bus.ConnectBoth();
            fxAllow.MasterSim.EmitVar("L:FSDT_GSX_DEPARTURE_STATE", (int)GsxServiceState.Callable);
            fxAllow.SlaveSim.EmitVar("L:FSDT_GSX_DEPARTURE_STATE", (int)GsxServiceState.Callable);
            fxAllow.SlaveSim.ExecutedExpressions.Clear();

            fxAllow.MasterSim.EmitVar("L:FSDT_GSX_DEPARTURE_STATE", (int)GsxServiceState.Requested);
            fxAllow.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(300));

            Assert.Equal([$"1 (>{GsxVars.MenuOpen})", $"4 (>{GsxVars.MenuChoice})"], fxAllow.SlaveSim.ExecutedExpressions);
        }
    }

    [Fact]
    public void MenuChoiceCorrelation_PreventsDuplicateTrigger_AndQueuesMultipleActionsSequentially()
    {
        using var fx = new DualGsxFixture(startConnected: false);
        fx.EnableGsxOnBoth();
        fx.Bus.ConnectBoth();

        fx.MasterSim.EmitVar("L:FSDT_GSX_REFUELING_STATE", (int)GsxServiceState.Callable);
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_REFUELING_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Host selects Refueling via GSX menu (choice 2), followed 100ms later by Couatl setting REFUELING_STATE = 4
        fx.MasterSim.EmitVar(GsxVars.MenuChoice, 2);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(100));
        fx.MasterSim.EmitVar("L:FSDT_GSX_REFUELING_STATE", (int)GsxServiceState.Requested);

        // Advance past menu open + spacing -> ONLY ONE menu choice (2) should have been executed on Slave!
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(1000));
        Assert.Equal([$"1 (>{GsxVars.MenuOpen})", $"2 (>{GsxVars.MenuChoice})"], fx.SlaveSim.ExecutedExpressions);

        // Now advance past correlation window and fire two rapid service triggers -> must serialize cleanly!
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(2));
        fx.SlaveSim.ExecutedExpressions.Clear();

        fx.MasterSim.EmitVar("L:FSDT_GSX_CATERING_STATE", (int)GsxServiceState.Callable);
        fx.MasterSim.EmitVar("L:FSDT_GSX_CATERING_STATE", (int)GsxServiceState.Requested); // slot 1
        fx.MasterSim.EmitVar("L:FSDT_GSX_BOARDING_STATE", (int)GsxServiceState.Requested); // slot 3

        // At t=0: first menu opens
        Assert.Equal([$"1 (>{GsxVars.MenuOpen})"], fx.SlaveSim.ExecutedExpressions);

        // At t=300ms: first choice (1) executes
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(300));
        Assert.Equal([$"1 (>{GsxVars.MenuOpen})", $"1 (>{GsxVars.MenuChoice})"], fx.SlaveSim.ExecutedExpressions);

        // At t=700ms (+400ms spacing): second menu opens
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(400));
        Assert.Equal(3, fx.SlaveSim.ExecutedExpressions.Count);
        Assert.Equal($"1 (>{GsxVars.MenuOpen})", fx.SlaveSim.ExecutedExpressions[2]);

        // At t=1000ms (+300ms menu delay): second choice (3) executes
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(300));
        Assert.Equal(
            [$"1 (>{GsxVars.MenuOpen})", $"1 (>{GsxVars.MenuChoice})", $"1 (>{GsxVars.MenuOpen})", $"3 (>{GsxVars.MenuChoice})"],
            fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public void SafeControlVars_SnapshotOnActivation_AndPreApplyCheckOnSlave()
    {
        using var fx = new DualGsxFixture(startConnected: false);

        // Host sets pax count before connecting
        fx.MasterSim.EmitVar("L:FSDT_GSX_NUMPASSENGERS_TOTAL", 180);
        fx.EnableGsxOnBoth();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Connect -> Master pushes safe control var snapshot to Slave
        fx.Bus.ConnectBoth();
        Assert.Contains("180 (>L:FSDT_GSX_NUMPASSENGERS_TOTAL)", fx.SlaveSim.ExecutedExpressions);

        // Live update from Host
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.MasterSim.EmitVar("L:FSDT_GSX_ENGINE_START_CONFIRMED", 1);
        Assert.Contains("1 (>L:FSDT_GSX_ENGINE_START_CONFIRMED)", fx.SlaveSim.ExecutedExpressions);

        // Duplicate identical value is skipped by pre-apply check
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.MasterSim.EmitVar("L:FSDT_GSX_ENGINE_START_CONFIRMED", 1);
        Assert.Empty(fx.SlaveSim.ExecutedExpressions);

        // Slave changing a GSX control var does NOT push back to Host
        fx.MasterSim.ExecutedExpressions.Clear();
        fx.SlaveSim.EmitVar("L:FSDT_GSX_NUMPASSENGERS_TOTAL", 99);
        Assert.Empty(fx.MasterSim.ExecutedExpressions);
    }

    [Fact]
    public void SmartSubmenuCheck_SkipsMenuOpenWhenSlaveMenuIsAlreadyOpen()
    {
        using var fx = new DualGsxFixture(startConnected: false);
        fx.EnableGsxOnBoth();
        fx.Bus.ConnectBoth();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Slave already has a GSX submenu open (L:FSDT_GSX_MENU_OPEN == 1)
        fx.SlaveSim.EmitVar(GsxVars.MenuOpen, 1);

        // Host selects submenu option 1 -> Slave must NOT send MENU_OPEN=1 again (would reset submenu!)
        fx.MasterSim.EmitVar(GsxVars.MenuChoice, 1);
        Assert.Equal([$"1 (>{GsxVars.MenuChoice})"], fx.SlaveSim.ExecutedExpressions);

        // Now Slave's menu closes (L:FSDT_GSX_MENU_OPEN == 0) -> next menu choice MUST open menu first!
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(500));
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.SlaveSim.EmitVar(GsxVars.MenuOpen, 0);

        fx.MasterSim.EmitVar(GsxVars.MenuChoice, 2);
        Assert.Equal([$"1 (>{GsxVars.MenuOpen})"], fx.SlaveSim.ExecutedExpressions);

        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(300));
        Assert.Equal([$"1 (>{GsxVars.MenuOpen})", $"2 (>{GsxVars.MenuChoice})"], fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public void StateSnapshotReconciliation_SyncsExistingServicesOnLateJoin_AndSyncsEquipmentDisconnect()
    {
        using var fx = new DualGsxFixture(allowSlavePushback: true, startConnected: false);

        // Before Slave joins: Host already has Jetway connected (L:FSDT_GSX_JETWAY=5) and GPU connected (1)
        fx.MasterSim.EmitVar("L:FSDT_GSX_OPERATEJETWAYS_STATE", (int)GsxServiceState.Completed);
        fx.MasterSim.EmitVar(GsxVars.JetwayState, 5);
        fx.MasterSim.EmitVar("L:FSDT_GSX_GPU_STATE", (int)GsxServiceState.Performing);
        fx.MasterSim.EmitVar(GsxVars.GpuConnected, 1);

        // Slave starts at gate with Jetway and GPU both Callable / disconnected
        fx.SlaveSim.EmitVar("L:FSDT_GSX_OPERATEJETWAYS_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.EmitVar(GsxVars.JetwayState, 0);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_GPU_STATE", (int)GsxServiceState.Callable);
        fx.SlaveSim.EmitVar(GsxVars.GpuConnected, 0);

        fx.EnableGsxOnBoth();
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Slave joins late -> Master pushes GsxStateSnapshot -> Slave reconciles BOTH Jetways (#5) and GPU (#7)!
        fx.Bus.ConnectBoth();
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(2));

        Assert.Contains($"5 (>{GsxVars.MenuChoice})", fx.SlaveSim.ExecutedExpressions);
        Assert.Contains($"7 (>{GsxVars.MenuChoice})", fx.SlaveSim.ExecutedExpressions);
        Assert.False(fx.SlaveGsx.CurrentStatus.StatesInSync);

        // Slave's Couatl reflects Jetway=5 & GPU=1 -> now in sync!
        fx.SlaveSim.EmitVar(GsxVars.JetwayState, 5);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_OPERATEJETWAYS_STATE", (int)GsxServiceState.Completed);
        fx.SlaveSim.EmitVar(GsxVars.GpuConnected, 1);
        fx.SlaveSim.EmitVar("L:FSDT_GSX_GPU_STATE", (int)GsxServiceState.Performing);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(400));
        Assert.True(fx.SlaveGsx.CurrentStatus.StatesInSync);

        // Host disconnects GPU (Performing -> Callable, GpuConnected=0) -> Slave triggers GPU toggle to disconnect!
        fx.Scheduler.AdvanceBy(TimeSpan.FromSeconds(10));
        fx.SlaveSim.ExecutedExpressions.Clear();
        fx.MasterSim.EmitVar(GsxVars.GpuConnected, 0);
        fx.MasterSim.EmitVar("L:FSDT_GSX_GPU_STATE", (int)GsxServiceState.Callable);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(500));

        Assert.Contains($"7 (>{GsxVars.MenuChoice})", fx.SlaveSim.ExecutedExpressions);
    }

    [Fact]
    public async Task GsxProfileSync_DetectsAirportProfileMismatch_AndSafelyTransfersIniWithBackup()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"fsc_gsx_prof_{Guid.NewGuid():N}");
        var hostDir = Path.Combine(tempRoot, "host_gsx");
        var slaveDir = Path.Combine(tempRoot, "slave_gsx");
        Directory.CreateDirectory(hostDir);
        Directory.CreateDirectory(slaveDir);

        try
        {
            // Host has EDDS-Aerosoft.ini; Slave has a different older EDDS-old.ini
            const string hostIniContent = "[general]\n[gate 9]\npushback = 3\npushbacklabels = Nose East|Nose West\n";
            File.WriteAllText(Path.Combine(hostDir, "EDDS-Aerosoft.ini"), hostIniContent);
            File.WriteAllText(Path.Combine(slaveDir, "EDDS-old.ini"), "[general]\nold=1\n");

            var bus = new InMemoryNetworkBus(startConnected: false);
            var masterSim = new FakeSimClient();
            var slaveSim = new FakeSimClient();
            using var masterSwitch = new MasterSwitch(masterSim, bus.MasterNet);
            using var slaveSwitch = new MasterSwitch(slaveSim, bus.SlaveNet);
            slaveSwitch.Join();

            var plan = new FsCopilot.Simulation.FlightPlan.SharedFlightPlanPacket(
                "101", "688469", "DLH123", "EDDS", "EDSB", "", "A320", "DCT", 14000, 30, 5000, 60000, 150,
                "EDDSEDSB", null, null, null);
            var fetcher = new InlineFetcher(plan);
            var deployer = new FsCopilot.Simulation.FlightPlan.FlightPlanDeployer(
                new FsCopilot.Simulation.Pmdg.PmdgOptionsManager([]), Path.Combine(tempRoot, "pln"), []);

            using var masterFp = new FsCopilot.Simulation.FlightPlan.FlightPlanSyncService(masterSim, bus.MasterNet, masterSwitch, fetcher, deployer);
            using var slaveFp = new FsCopilot.Simulation.FlightPlan.FlightPlanSyncService(slaveSim, bus.SlaveNet, slaveSwitch, fetcher, deployer);

            using var masterProf = new GsxProfileSyncService(bus.MasterNet, masterSwitch, masterFp, "MASTER", hostDir);
            using var slaveProf = new GsxProfileSyncService(bus.SlaveNet, slaveSwitch, slaveFp, "SLAVE", slaveDir);

            bus.ConnectBoth();
            await masterFp.FetchAndSyncSimBriefAsync("688469");

            // Mismatch detected on Slave with one-click Sync from Host enabled!
            Assert.True(slaveProf.CurrentStatus.HasComparison);
            Assert.False(slaveProf.CurrentStatus.AllMatched);
            Assert.True(slaveProf.CurrentStatus.RequiresReview);
            Assert.True(slaveProf.CurrentStatus.CanSyncFromHost);

            // Slave clicks Sync from Host -> Host transfers EDDS-Aerosoft.ini, Slave backs up EDDS-old.ini!
            slaveProf.SyncProfilesFromHost();

            Assert.True(File.Exists(Path.Combine(slaveDir, "EDDS-Aerosoft.ini")));
            Assert.Equal(hostIniContent, File.ReadAllText(Path.Combine(slaveDir, "EDDS-Aerosoft.ini")));
            Assert.False(File.Exists(Path.Combine(slaveDir, "EDDS-old.ini")));
            Assert.True(File.Exists(Path.Combine(slaveDir, "_FsCopilot_Backup", "EDDS-old.ini")));
            Assert.True(slaveProf.CurrentStatus.AllMatched);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class InlineFetcher(FsCopilot.Simulation.FlightPlan.SharedFlightPlanPacket plan)
        : FsCopilot.Simulation.FlightPlan.ISimBriefFetcher
    {
        public Task<FsCopilot.Simulation.FlightPlan.SharedFlightPlanPacket?> FetchAsync(string userOrPilotId, CancellationToken ct) =>
            Task.FromResult<FsCopilot.Simulation.FlightPlan.SharedFlightPlanPacket?>(plan);
    }
}
