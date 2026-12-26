namespace FsCopilot.Tests;

using System.Runtime.InteropServices;
using System.Text;
using FsCopilot.Connection;
using FsCopilot.Simulation;
using FsCopilot.Simulation.Pmdg;
using Xunit;

public class CommBusChunkerTests
{
    [Fact]
    public void SmallPayload_PassesThroughWithoutChunking()
    {
        var chunker = new CommBusChunker();
        const string json = "{\"type\":\"hevent\",\"name\":\"AS1000_PFD_ENT_Push\"}";

        var frames = chunker.Split(json);
        Assert.Single(frames);
        Assert.Equal(json, frames[0]);
        Assert.Equal(json, chunker.Receive(frames[0]));
    }

    [Fact]
    public void LargePayload_SplitsUnder512BytesAndReassemblesOutOfOrder()
    {
        var sender = new CommBusChunker();
        var receiver = new CommBusChunker();

        var items = Enumerable.Range(0, 40)
            .Select(i => $"{{\"id\":\"fsc_{i}\",\"type\":\"checked\",\"value\":\"{(i % 2)}\"}}");
        var largeJson = $"{{\"type\":\"dom_snapshot\",\"instrument\":\"PMDG_UFT\",\"items\":[{string.Join(',', items)}]}}";

        var frames = sender.Split(largeJson);
        Assert.True(frames.Count > 3);
        Assert.All(frames, f => Assert.True(Encoding.UTF8.GetByteCount(f) < 512));

        // Deliver out-of-order (reverse order)
        string? result = null;
        for (var i = frames.Count - 1; i >= 0; i--)
        {
            var received = receiver.Receive(frames[i]);
            if (i > 0) Assert.Null(received);
            else result = received;
        }

        Assert.Equal(largeJson, result);
    }

    [Fact]
    public void InteractCodec_RoundTripsContextAndExpectedState()
    {
        var codec = new Coordinator.InteractCodec();
        var original = new Interact("PMDG_UFT", "checked", "fsc_1234", "1", "tab:Checklist|hdr:Preflight", "checked:1");

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            codec.Encode(original, bw);

        ms.Position = 0;
        using var br = new BinaryReader(ms, Encoding.UTF8);
        var decoded = codec.Decode(br);

        Assert.Equal(original, decoded);
    }
}

public class PmdgAvionicsSyncTests
{
    private sealed class DualPmdgFixture : IDisposable
    {
        public FakeTimeProvider Time { get; } = new();
        public ManualScheduler Scheduler { get; }
        public InMemoryNetworkBus Bus { get; }
        public FakeSimClient MasterSim { get; } = new();
        public FakeSimClient SlaveSim { get; } = new();
        public MasterSwitch MasterSwitch { get; }
        public MasterSwitch SlaveSwitch { get; }
        public PmdgAvionicsSyncService MasterPmdg { get; }
        public PmdgAvionicsSyncService SlavePmdg { get; }

        public DualPmdgFixture(string? slaveOpenEclExpr = null)
        {
            Bus = new(startConnected: false);
            Scheduler = new(Time);
            MasterSwitch = new(MasterSim, Bus.MasterNet);
            SlaveSwitch = new(SlaveSim, Bus.SlaveNet);
            SlaveSwitch.Join();

            var opts = new PmdgSyncOptions
            {
                CduDigestDebounce = TimeSpan.FromMilliseconds(200),
                SlaveOpenEclExpression = slaveOpenEclExpr,
                Scheduler = Scheduler
            };

            MasterPmdg = new(MasterSim, Bus.MasterNet, MasterSwitch, opts);
            SlavePmdg = new(SlaveSim, Bus.SlaveNet, SlaveSwitch, opts);
        }

        public void Dispose()
        {
            MasterPmdg.Dispose();
            SlavePmdg.Dispose();
            MasterSwitch.Dispose();
            SlaveSwitch.Dispose();
        }
    }

    [Fact]
    public void PmdgCduRawScreen_MatchesOfficial1009ByteColumnMajorLayout()
    {
        Assert.Equal(1009, Marshal.SizeOf<PmdgCduRawScreen>());

        var rows = new string[14];
        rows[0] = "  ACT RTE 1 LEGS   1/3";
        rows[2] = "KLAX  250/10000";
        rows[13] = "INVALID ENTRY";

        var raw = PmdgCduScreen.BuildRaw(powered: true, rows);
        var parsed = PmdgCduScreen.Parse(0, in raw);

        Assert.True(parsed.Powered);
        Assert.Equal("ACT RTE 1 LEGS   1/3", parsed.PageTitle);
        Assert.Equal("KLAX  250/10000", parsed.Lines[2]);
        Assert.Equal("INVALID ENTRY", parsed.Scratchpad);
    }

    [Fact]
    public void PmdgAvionicsSync_DetectsCduInSync_PageMismatch_ContentMismatch_AndMissingBroadcast()
    {
        using var fx = new DualPmdgFixture();

        // Non-PMDG aircraft -> stays inactive
        fx.MasterSim.EmitAircraft("Asobo_C172sp_AS1000");
        fx.SlaveSim.EmitAircraft("Asobo_C172sp_AS1000");
        Assert.False(fx.MasterPmdg.CurrentStatus.IsPmdg777Active);
        Assert.False(fx.SlavePmdg.CurrentStatus.IsPmdg777Active);

        // Load PMDG 777 on both and connect
        fx.MasterSim.EmitAircraft("PMDG_777_300ER");
        fx.SlaveSim.EmitAircraft("PMDG_777_300ER");
        fx.Bus.ConnectBoth();

        Assert.True(fx.MasterPmdg.CurrentStatus.IsPmdg777Active);
        Assert.True(fx.SlavePmdg.CurrentStatus.IsPmdg777Active);

        // Master emits CDU-L on ACT RTE 1 LEGS, Slave hasn't enabled EnableCDUBroadcast yet
        var legsScreen = PmdgCduScreen.BuildRaw(true, ["ACT RTE 1 LEGS", "", "WAYPT1"]);
        fx.MasterSim.EmitClientData("PMDG_777X_CDU_0", legsScreen);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(250));

        Assert.False(fx.SlavePmdg.CurrentStatus.AllCdusInSync);
        Assert.Contains("EnableCDUBroadcast", fx.SlavePmdg.CurrentStatus.MismatchSummary);

        // Slave enables broadcast but is on INIT REF -> PageMismatch
        var initRefScreen = PmdgCduScreen.BuildRaw(true, ["INIT REF", "", "IDENT"]);
        fx.SlaveSim.EmitClientData("PMDG_777X_CDU_0", initRefScreen);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(250));

        Assert.False(fx.SlavePmdg.CurrentStatus.AllCdusInSync);
        Assert.Contains("page mismatch", fx.SlavePmdg.CurrentStatus.MismatchSummary);
        Assert.Contains("ACT RTE 1 LEGS", fx.SlavePmdg.CurrentStatus.MismatchSummary);

        // Slave switches to ACT RTE 1 LEGS with different waypoint -> ContentMismatch
        var legsDifferent = PmdgCduScreen.BuildRaw(true, ["ACT RTE 1 LEGS", "", "WAYPT2"]);
        fx.SlaveSim.EmitClientData("PMDG_777X_CDU_0", legsDifferent);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(250));

        Assert.False(fx.SlavePmdg.CurrentStatus.AllCdusInSync);
        Assert.Contains("content differs", fx.SlavePmdg.CurrentStatus.MismatchSummary);

        // Slave matches Master exactly -> Verified In Sync!
        fx.SlaveSim.EmitClientData("PMDG_777X_CDU_0", legsScreen);
        fx.Scheduler.AdvanceBy(TimeSpan.FromMilliseconds(250));

        Assert.True(fx.SlavePmdg.CurrentStatus.AllCdusInSync);
        Assert.Null(fx.SlavePmdg.CurrentStatus.MismatchSummary);
    }

    [Fact]
    public void PmdgAvionicsSync_TracksEclPageStateAndAlignsSlaveWhenConfigured()
    {
        const string openEclExpr = "536870912 (>K:#69857)";
        using var fx = new DualPmdgFixture(slaveOpenEclExpr: openEclExpr);

        fx.MasterSim.EmitAircraft("PMDG_777F");
        fx.SlaveSim.EmitAircraft("PMDG_777F");
        fx.Bus.ConnectBoth();

        // Both start with ECL closed
        fx.MasterSim.EmitVar("L:PMDG_777_ECL_ACTIVE", 0);
        fx.SlaveSim.EmitVar("L:PMDG_777_ECL_ACTIVE", 0);
        fx.SlaveSim.ExecutedExpressions.Clear();

        // Master opens CHKL (ECL) -> Slave detects mismatch & executes configured ECL open expression
        fx.MasterSim.EmitVar("L:PMDG_777_ECL_ACTIVE", 1);

        Assert.False(fx.SlavePmdg.CurrentStatus.EclInSync);
        Assert.Contains("ECL open on Master", fx.SlavePmdg.CurrentStatus.MismatchSummary);
        Assert.Single(fx.SlaveSim.ExecutedExpressions);
        Assert.Equal(openEclExpr, fx.SlaveSim.ExecutedExpressions[0]);

        // Slave's MFD switches to CHKL -> EclInSync becomes true!
        fx.SlaveSim.EmitVar("L:PMDG_777_ECL_ACTIVE", 1);
        Assert.True(fx.SlavePmdg.CurrentStatus.EclInSync);
        Assert.Null(fx.SlavePmdg.CurrentStatus.MismatchSummary);
    }
}
