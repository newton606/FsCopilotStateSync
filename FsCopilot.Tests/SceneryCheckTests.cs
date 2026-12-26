namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using FsCopilot.Simulation.FlightPlan;
using FsCopilot.Simulation.Pmdg;
using FsCopilot.Simulation.Scenery;
using Xunit;

public class SceneryCheckTests : IDisposable
{
    private readonly string _tempRoot;

    public SceneryCheckTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"fsc_scenery_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void SceneryScanner_MatchesCommunityAndOfficialScenery_IgnoresLiveries_AndFallsBackToDefault()
    {
        var community = Path.Combine(_tempRoot, "Community");
        var official = Path.Combine(_tempRoot, "Official");

        // Community KJFK scenery (should beat Official KJFK)
        CreatePackage(community, "inibuilds-airport-kjfk-new-york", "SCENERY", "iniBuilds KJFK", "iniBuilds", "1.2.0");
        CreatePackage(official, "asobo-airport-kjfk-new-york", "SCENERY", "Asobo KJFK", "Asobo", "1.0.0");

        // Non-scenery livery containing EDDF in folder name -> MUST be ignored!
        CreatePackage(community, "livery-a350-eddf-special", "LIVERY", "EDDF Special Livery", "Painter", "1.0.0");

        // Official EDDF scenery (matched by manifest title even though folder doesn't contain EDDF)
        CreatePackage(official, "aerosoft-frankfurt-main", "SCENERY", "Aerosoft Airport EDDF Frankfurt", "Aerosoft", "1.0.3");

        var scanner = new SceneryScanner([(community, "Community"), (official, "Official")]);
        var results = scanner.ScanAirports(["KJFK", "EDDF", "EGLL"]);

        Assert.Equal(3, results.Length);

        var kjfk = results.Single(r => r.Icao == "KJFK");
        Assert.Equal("Community", kjfk.Source);
        Assert.Equal("iniBuilds KJFK", kjfk.Title);
        Assert.Equal("1.2.0", kjfk.Version);

        var eddf = results.Single(r => r.Icao == "EDDF");
        Assert.Equal("Official", eddf.Source);
        Assert.Equal("Aerosoft Airport EDDF Frankfurt", eddf.Title);
        Assert.Equal("1.0.3", eddf.Version);

        var egll = results.Single(r => r.Icao == "EGLL");
        Assert.True(egll.IsDefault);
        Assert.Equal("Default MSFS", egll.DisplayName);
    }

    [Fact]
    public async Task SceneryCheckService_DetectsDepartureAndArrivalDiscrepancies_AllowsAccept_AndRechecksToMatch()
    {
        var masterComm = Path.Combine(_tempRoot, "master_comm");
        var slaveComm = Path.Combine(_tempRoot, "slave_comm");

        // Master has KJFK v1.2.0 + Aerosoft EDDF v1.0.3
        CreatePackage(masterComm, "inibuilds-airport-kjfk", "SCENERY", "iniBuilds KJFK", "iniBuilds", "1.2.0");
        CreatePackage(masterComm, "aerosoft-airport-eddf", "SCENERY", "Aerosoft EDDF", "Aerosoft", "1.0.3");

        // Slave has KJFK v1.1.0 (version mismatch) and NO EDDF addon (addon mismatch -> Default MSFS)
        CreatePackage(slaveComm, "inibuilds-airport-kjfk", "SCENERY", "iniBuilds KJFK", "iniBuilds", "1.1.0");

        var plan = new SharedFlightPlanPacket(
            OfpId: "OFP-42",
            SimBriefUser: "Captain",
            Callsign: "DLH401",
            OriginIcao: "KJFK",
            DestinationIcao: "EDDF",
            AlternateIcao: "",
            AircraftIcao: "A359",
            Route: "BETTE N45A DOGAL",
            CruiseAltitudeFt: 37000,
            CostIndex: 40,
            BlockFuelKg: 55000,
            ZeroFuelWeightKg: 180000,
            PassengerCount: 290,
            CoRouteName: "KJFKEDDF01",
            PmdgRteContent: null,
            PmdgWxContent: null,
            MsfsPlnContent: null);

        var fetcher = new StubFetcher(plan);
        var bus = new InMemoryNetworkBus(startConnected: false);
        var masterSim = new FakeSimClient();
        var slaveSim = new FakeSimClient();

        using var masterSwitch = new MasterSwitch(masterSim, bus.MasterNet);
        using var slaveSwitch = new MasterSwitch(slaveSim, bus.SlaveNet);
        slaveSwitch.Join();

        var pmdgOpts = new PmdgOptionsManager([]);
        using var masterFp = new FlightPlanSyncService(masterSim, bus.MasterNet, masterSwitch, fetcher, new FlightPlanDeployer(pmdgOpts, _tempRoot));
        using var slaveFp = new FlightPlanSyncService(slaveSim, bus.SlaveNet, slaveSwitch, fetcher, new FlightPlanDeployer(pmdgOpts, _tempRoot));

        var masterScanner = new SceneryScanner([(masterComm, "Community")]);
        var slaveScanner = new SceneryScanner([(slaveComm, "Community")]);

        using var masterScenery = new SceneryCheckService(bus.MasterNet, masterFp, masterScanner, "MASTER");
        using var slaveScenery = new SceneryCheckService(bus.SlaveNet, slaveFp, slaveScanner, "SLAVE");

        bus.ConnectBoth();
        await masterFp.FetchAndSyncSimBriefAsync("Captain");

        // Both peers detect DEP KJFK version mismatch + ARR EDDF addon mismatch
        Assert.True(masterScenery.CurrentStatus.HasComparison);
        Assert.True(masterScenery.CurrentStatus.HasDiscrepancy);
        Assert.True(masterScenery.CurrentStatus.RequiresReview);
        Assert.Contains("DEP KJFK", masterScenery.CurrentStatus.WarningDetails);
        Assert.Contains("ARR EDDF", masterScenery.CurrentStatus.WarningDetails);

        Assert.True(slaveScenery.CurrentStatus.HasDiscrepancy);
        Assert.True(slaveScenery.CurrentStatus.RequiresReview);
        Assert.Equal(SceneryMatchState.VersionMismatch, slaveScenery.CurrentStatus.Airports.Single(a => a.Icao == "KJFK").State);
        Assert.Equal(SceneryMatchState.AddonMismatch, slaveScenery.CurrentStatus.Airports.Single(a => a.Icao == "EDDF").State);

        // User accepts discrepancies -> banner clears & accepted flag set
        slaveScenery.AcceptDiscrepancies();
        Assert.True(slaveScenery.CurrentStatus.DiscrepancyAccepted);
        Assert.False(slaveScenery.CurrentStatus.RequiresReview);
        Assert.Contains("accepted", slaveScenery.CurrentStatus.Summary);

        // Slave updates KJFK to v1.2.0 and installs Aerosoft EDDF v1.0.3, then Rechecks -> AllMatched!
        CreatePackage(slaveComm, "inibuilds-airport-kjfk", "SCENERY", "iniBuilds KJFK", "iniBuilds", "1.2.0");
        CreatePackage(slaveComm, "aerosoft-airport-eddf", "SCENERY", "Aerosoft EDDF", "Aerosoft", "1.0.3");
        slaveScenery.RecheckScenery();

        Assert.True(slaveScenery.CurrentStatus.AllMatched);
        Assert.False(slaveScenery.CurrentStatus.HasDiscrepancy);
        Assert.Equal("Scenery: KJFK ✓, EDDF ✓", slaveScenery.CurrentStatus.Summary);
        Assert.True(masterScenery.CurrentStatus.AllMatched);
    }

    private static void CreatePackage(string root, string folder, string contentType, string title, string creator, string version)
    {
        var dir = Path.Combine(root, folder);
        Directory.CreateDirectory(Path.Combine(dir, "scenery"));
        var manifest = $$"""
            {
              "content_type": "{{contentType}}",
              "title": "{{title}}",
              "creator": "{{creator}}",
              "package_version": "{{version}}"
            }
            """;
        File.WriteAllText(Path.Combine(dir, "manifest.json"), manifest);
    }

    private sealed class StubFetcher(SharedFlightPlanPacket plan) : ISimBriefFetcher
    {
        public Task<SharedFlightPlanPacket?> FetchAsync(string userOrPilotId, CancellationToken ct) =>
            Task.FromResult<SharedFlightPlanPacket?>(plan);
    }
}
