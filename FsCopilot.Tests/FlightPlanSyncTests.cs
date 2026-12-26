namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using FsCopilot.Simulation.FlightPlan;
using FsCopilot.Simulation.Pmdg;
using Xunit;

public class FlightPlanSyncTests : IDisposable
{
    private readonly string _tempRoot;

    public FlightPlanSyncTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"fsc_fp_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public void SimBriefParser_ParsesOfpJson_ConvertsLbsToKg_AndExtractsDownloadUrls()
    {
        const string sampleJson = """
            {
              "params": { "request_id": "998877", "units": "lbs" },
              "origin": { "icao_code": "KJFK" },
              "destination": { "icao_code": "EDDF" },
              "alternate": { "icao_code": "EDDK" },
              "atc": { "callsign": "DLH401" },
              "aircraft": { "icaocode": "B77W" },
              "general": {
                "route": "BETTE3 BETTE N45A TUDEP NATX DOGAL BEXET",
                "initial_altitude": "35000",
                "costindex": "45"
              },
              "fuel": { "plan_ramp": "100000" },
              "weights": { "est_zfw": "400000", "pax_count": "284" },
              "files": { "directory": "https://www.simbrief.com/ofp/flightplans/" },
              "fms_downloads": {
                "pmr": { "link": "KJFKEDDF_PMR.rte" },
                "pmw": { "link": "KJFKEDDF.wx" },
                "m24": { "link": "KJFKEDDF_M24.pln" },
                "ina": { "link": "KJFKEDDF_INA.fpl" }
              }
            }
            """;

        var plan = SimBriefFetcher.ParseOfpJson(sampleJson, "123456", out var links);
        Assert.NotNull(plan);
        Assert.Equal("KJFK", plan.OriginIcao);
        Assert.Equal("EDDF", plan.DestinationIcao);
        Assert.Equal("EDDK", plan.AlternateIcao);
        Assert.Equal("DLH401", plan.Callsign);
        Assert.Equal("B77W", plan.AircraftIcao);
        Assert.Equal(35000, plan.CruiseAltitudeFt);
        Assert.Equal(45, plan.CostIndex);
        Assert.Equal(284, plan.PassengerCount);
        Assert.Equal("KJFKEDDF", plan.CoRouteName);
        Assert.InRange(plan.BlockFuelKg, 45350, 45370); // 100,000 lbs -> ~45,359 kg
        Assert.InRange(plan.ZeroFuelWeightKg, 181430, 181445);
        Assert.Equal("https://www.simbrief.com/ofp/flightplans/KJFKEDDF_PMR.rte", links.PmdgRteUrl);
        Assert.Equal("https://www.simbrief.com/ofp/flightplans/KJFKEDDF.wx", links.PmdgWxUrl);
        Assert.Equal("https://www.simbrief.com/ofp/flightplans/KJFKEDDF_M24.pln", links.MsfsPlnUrl);
        Assert.Equal("https://www.simbrief.com/ofp/flightplans/KJFKEDDF_INA.fpl", links.IniA350FplUrl);
    }

    [Fact]
    public async Task FlightPlanSyncService_SyncsOnFetchAndLateJoin_DeploysAircraftSpecificFiles_AndPersistsSimBriefId()
    {
        var masterPmdgRoot = Path.Combine(_tempRoot, "master_pmdg");
        var slavePmdgRoot = Path.Combine(_tempRoot, "slave_pmdg");
        var slavePlnDir = Path.Combine(_tempRoot, "slave_pln");
        var masterPlnDir = Path.Combine(_tempRoot, "master_pln");

        Directory.CreateDirectory(Path.Combine(masterPmdgRoot, "pmdg-aircraft-77w", "work"));
        Directory.CreateDirectory(Path.Combine(slavePmdgRoot, "pmdg-aircraft-77w", "work"));
        Directory.CreateDirectory(Path.Combine(slavePmdgRoot, "inibuilds-aircraft-a350", "work"));

        var fakePlan = new SharedFlightPlanPacket(
            OfpId: "555",
            SimBriefUser: "CaptainDemo",
            Callsign: "BAW117",
            OriginIcao: "EGLL",
            DestinationIcao: "KJFK",
            AlternateIcao: "KEWR",
            AircraftIcao: "B77W",
            Route: "CPT UL9 KENET UN14 BAKUR",
            CruiseAltitudeFt: 36000,
            CostIndex: 60,
            BlockFuelKg: 52000,
            ZeroFuelWeightKg: 195000,
            PassengerCount: 250,
            CoRouteName: "../../EGLLKJFK", // adversarial path traversal test -> sanitized!
            PmdgRteContent: "PMDG RTE CONTENT",
            PmdgWxContent: "PMDG WX CONTENT",
            MsfsPlnContent: "<SimBase.Document>PLN</SimBase.Document>",
            IniA350FplContent: "AIRLINE BAW\nADEP EGLL\nADES KJFK");

        var fetcher = new FakeSimBriefFetcher(fakePlan);
        var bus = new InMemoryNetworkBus(startConnected: false);
        var masterSim = new FakeSimClient();
        var slaveSim = new FakeSimClient();

        using var masterSwitch = new MasterSwitch(masterSim, bus.MasterNet);
        using var slaveSwitch = new MasterSwitch(slaveSim, bus.SlaveNet);
        slaveSwitch.Join();

        var masterDeployer = new FlightPlanDeployer(new PmdgOptionsManager([masterPmdgRoot]), masterPlnDir, [masterPmdgRoot]);
        var slaveDeployer = new FlightPlanDeployer(new PmdgOptionsManager([slavePmdgRoot]), slavePlnDir, [slavePmdgRoot]);

        using var masterFp = new FlightPlanSyncService(masterSim, bus.MasterNet, masterSwitch, fetcher, masterDeployer);
        using var slaveFp = new FlightPlanSyncService(slaveSim, bus.SlaveNet, slaveSwitch, fetcher, slaveDeployer);

        // Both running PMDG 777 -> Master fetches SimBrief BEFORE Slave connects
        masterSim.EmitAircraft("PMDG 777-300ER");
        slaveSim.EmitAircraft("PMDG 777-300ER");

        var ok = await masterFp.FetchAndSyncSimBriefAsync("CaptainDemo");
        Assert.True(ok);
        Assert.True(masterFp.CurrentStatus.PmdgRteSaved);
        Assert.Empty(masterSim.LoadedFlightPlans); // PMDG skips SimConnect FlightPlanLoad!

        // Slave joins late -> Master automatically pushes active OFP!
        bus.ConnectBoth();

        Assert.True(slaveFp.CurrentStatus.HasPlan);
        Assert.True(slaveFp.CurrentStatus.PmdgRteSaved);
        Assert.Contains("EGLL → KJFK", slaveFp.CurrentStatus.Summary);
        Assert.Empty(slaveSim.LoadedFlightPlans); // PMDG skips native FlightPlanLoad!

        // Verify sanitized PMDG .rte and .wx files exist inside Slave's PMDG 777 work folder
        var slaveRtePath = Path.Combine(slavePmdgRoot, "pmdg-aircraft-77w", "work", "Flightplans", "EGLLKJFK.rte");
        var slaveWxPath = Path.Combine(slavePmdgRoot, "pmdg-aircraft-77w", "work", "WX", "EGLLKJFK.wx");
        Assert.True(File.Exists(slaveRtePath));
        Assert.True(File.Exists(slaveWxPath));
        Assert.Equal("PMDG RTE CONTENT", File.ReadAllText(slaveRtePath));
        Assert.Equal("PMDG WX CONTENT", File.ReadAllText(slaveWxPath));

        // Switch Slave to iniBuilds A350 ("A350") -> deploys .fpl to A350 folder, does NOT deploy PMDG or call FlightPlanLoad!
        slaveSim.EmitAircraft("A350");
        await masterFp.FetchAndSyncSimBriefAsync("CaptainDemo");
        Assert.Empty(slaveSim.LoadedFlightPlans);
        Assert.False(slaveFp.CurrentStatus.PmdgRteSaved);
        var slaveA350Fpl = Path.Combine(slavePmdgRoot, "inibuilds-aircraft-a350", "work", "flightplans", "EGLLKJFK_INA.fpl");
        Assert.True(File.Exists(slaveA350Fpl));
        Assert.Contains("ADEP EGLL", File.ReadAllText(slaveA350Fpl));

        // Now switch Slave to a stock Working Title aircraft (G1000) and re-sync -> SimConnect FlightPlanLoad IS called!
        slaveSim.EmitAircraft("Asobo_C172sp_AS1000");
        await masterFp.FetchAndSyncSimBriefAsync("CaptainDemo");

        Assert.Single(slaveSim.LoadedFlightPlans);
        Assert.EndsWith("EGLLKJFK", slaveSim.LoadedFlightPlans[0]);
        Assert.True(slaveFp.CurrentStatus.MsfsPlnLoaded);

        // Verify UserSettings persists SimBrief ID across restarts
        var settingsPath = Path.Combine(_tempRoot, "settings.json");
        var settings1 = new UserSettings(settingsPath);
        settings1.SetSimBriefUser("688469");
        var settings2 = new UserSettings(settingsPath);
        Assert.Equal("688469", settings2.SimBriefUser);
    }

    private sealed class FakeSimBriefFetcher(SharedFlightPlanPacket? plan) : ISimBriefFetcher
    {
        public Task<SharedFlightPlanPacket?> FetchAsync(string userOrPilotId, CancellationToken ct) =>
            Task.FromResult(plan);
    }
}
