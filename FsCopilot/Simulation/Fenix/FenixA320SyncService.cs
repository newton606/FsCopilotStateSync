namespace FsCopilot.Simulation.Fenix;

using Connection;
using Network;

public static class FenixA320Vars
{
    // Core Fenix A319 / A320 / A321 FCU Managed/Selected & target LVars
    public const string SpeedManaged = "L:I_FCU_SPEED_MANAGED";
    public const string HeadingManaged = "L:I_FCU_HEADING_MANAGED";
    public const string AltitudeManaged = "L:I_FCU_ALTITUDE_MANAGED";
    public const string FcuSpeed = "L:N_FCU_SPEED";
    public const string FcuHeading = "L:N_FCU_HEADING";
    public const string FcuAltitude = "L:N_FCU_ALTITUDE";
    public const string FcuVs = "L:N_FCU_VS";
    public const string FcuTrkFpaMode = "L:I_FCU_TRACK_FPA_MODE";
    public const string FcuAltitudeScale = "L:S_FCU_ALTITUDE_SCALE";
    public const string Ap1Active = "L:I_FCU_AP1";
    public const string Ap2Active = "L:I_FCU_AP2";
    public const string AthrActive = "L:I_FCU_ATHR";

    // ECAM SD Page context
    public const string EcamActivePage = "L:N_ECAM_PAGE";

    /// <summary>
    /// Core functional Fenix A320 family overhead (49VU) &amp; rear-bulkhead (121VU–125VU)
    /// circuit breaker LVars (0 = pushed/in, 1 = pulled/popped in Fenix conventions).
    /// Additional breakers can be appended via FenixA320SyncOptions.ExtraCircuitBreakers.
    /// </summary>
    public static readonly string[] DefaultCircuitBreakers =
    [
        // Flight Controls (ELAC / SEC / FAC / SFCC)
        "L:S_OH_CB_ELAC1",
        "L:S_OH_CB_ELAC2",
        "L:S_OH_CB_SEC1",
        "L:S_OH_CB_SEC2",
        "L:S_OH_CB_SEC3",
        "L:S_OH_CB_FAC1",
        "L:S_OH_CB_FAC2",
        "L:S_OH_CB_SFCC1_SLAT",
        "L:S_OH_CB_SFCC1_FLAP",
        "L:S_OH_CB_SFCC2_SLAT",
        "L:S_OH_CB_SFCC2_FLAP",
        // Autoflight / Navigation (FMGC / FCU / ADIRU / GPWS / TCAS)
        "L:S_OH_CB_FMGC1",
        "L:S_OH_CB_FMGC2",
        "L:S_OH_CB_FCU1",
        "L:S_OH_CB_FCU2",
        "L:S_OH_CB_ADIRU1",
        "L:S_OH_CB_ADIRU2",
        "L:S_OH_CB_ADIRU3",
        "L:S_OH_CB_GPWS",
        "L:S_OH_CB_TCAS",
        // Gear / Brakes (LGCIU / BSCU)
        "L:S_OH_CB_LGCIU1",
        "L:S_OH_CB_LGCIU2",
        "L:S_OH_CB_BSCU1",
        "L:S_OH_CB_BSCU2",
        // Engines / APU / Fuel / Hydraulics / Air Cond
        "L:S_OH_CB_FADEC1_A",
        "L:S_OH_CB_FADEC1_B",
        "L:S_OH_CB_FADEC2_A",
        "L:S_OH_CB_FADEC2_B",
        "L:S_OH_CB_APU_ECB",
        "L:S_OH_CB_FUEL_PUMP_L1",
        "L:S_OH_CB_FUEL_PUMP_L2",
        "L:S_OH_CB_FUEL_PUMP_R1",
        "L:S_OH_CB_FUEL_PUMP_R2",
        "L:S_OH_CB_HYD_BLUE_PUMP",
        "L:S_OH_CB_HYD_YELLOW_ELEC",
        "L:S_OH_CB_PACK1",
        "L:S_OH_CB_PACK2",
        "L:S_OH_CB_BLEED1",
        "L:S_OH_CB_BLEED2",
        // Comms / Displays / Lighting
        "L:S_OH_CB_VHF1",
        "L:S_OH_CB_VHF2",
        "L:S_OH_CB_EIS_DMC1",
        "L:S_OH_CB_EIS_DMC2",
        "L:S_OH_CB_EIS_DMC3",
        "L:S_OH_CB_SDAC1",
        "L:S_OH_CB_SDAC2",
        "L:S_OH_CB_FWC1",
        "L:S_OH_CB_FWC2"
    ];
}

public sealed record FenixA320SyncOptions
{
    public static readonly FenixA320SyncOptions Default = new();

    public Func<string, bool> AircraftMatcher { get; init; } = name =>
        (name.Contains("FNX", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Fenix", StringComparison.OrdinalIgnoreCase)) &&
        (name.Contains("319", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("320", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("321", StringComparison.OrdinalIgnoreCase));

    public TimeSpan FcuDigestDebounce { get; init; } = TimeSpan.FromMilliseconds(200);
    public IReadOnlyList<string> CircuitBreakers { get; init; } = FenixA320Vars.DefaultCircuitBreakers;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public IScheduler Scheduler { get; init; } = DefaultScheduler.Instance;
}

public sealed record FenixA320Status(
    bool IsFenixActive,
    bool FcuInSync,
    int PulledBreakerCount,
    int TrackedBreakerCount,
    string? MismatchSummary)
{
    public static readonly FenixA320Status Inactive = new(false, true, 0, 0, null);
}

/// <summary>
/// Provides Fenix A319 / A320 / A321 family-specific synchronization &amp; verification:
///   1. Verifies FCU Managed vs. Selected modes &amp; targets Master -&gt; Slave (FenixFcuDigest).
///   2. Synchronizes Fenix functional Circuit Breakers bidirectionally with pre-apply state checks,
///      value-aware echo suppression, and sparse peer-join snapshots (syncing pulled/differing CBs
///      without flooding MSFS with hundreds of no-op writes).
/// </summary>
public sealed class FenixA320SyncService : IDisposable
{
    private readonly ISimClient _sim;
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly FenixA320SyncOptions _options;
    private readonly EchoSuppressor _breakerEcho;
    private readonly CompositeDisposable _d = new();
    private readonly SerialDisposable _aircraftSubs = new();
    private readonly Subject<Unit> _fcuDirty = new();
    private readonly BehaviorSubject<FenixA320Status> _status = new(FenixA320Status.Inactive);
    private readonly Lock _gate = new();

    private readonly HashSet<string> _knownPeers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _localBreakers = new(StringComparer.Ordinal);

    private bool _isFenixActive;
    private bool _hasConnectedPeers;
    private FcuState _localFcu = new();
    private bool _hasLocalFcu;
    private FenixFcuDigest? _masterFcu;

    public IObservable<FenixA320Status> Status => _status.AsObservable();
    public FenixA320Status CurrentStatus => _status.Value;

    public FenixA320SyncService(ISimClient sim, INetwork net, MasterSwitch masterSwitch)
        : this(sim, net, masterSwitch, FenixA320SyncOptions.Default)
    {
    }

    public FenixA320SyncService(
        ISimClient sim,
        INetwork net,
        MasterSwitch masterSwitch,
        FenixA320SyncOptions options)
    {
        _sim = sim;
        _net = net;
        _masterSwitch = masterSwitch;
        _options = options;
        _breakerEcho = new(options.TimeProvider);

        _net.RegisterPacket<FenixFcuDigest, FenixFcuDigest.Codec>();
        _net.RegisterPacket<FenixBreakerUpdate, FenixBreakerUpdate.Codec>();
        _net.RegisterPacket<FenixBreakerSnapshot, FenixBreakerSnapshot.Codec>();

        _d.Add(_aircraftSubs);
        _d.Add(_sim.Aircraft.Subscribe(OnAircraftChanged));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => OnRoleChanged()));
        _d.Add(_net.Stream<FenixFcuDigest>().Subscribe(OnRemoteFcuDigest));
        _d.Add(_net.Stream<FenixBreakerUpdate>().Subscribe(OnRemoteBreakerUpdate));
        _d.Add(_net.Stream<FenixBreakerSnapshot>().Subscribe(OnRemoteBreakerSnapshot));

        var fcuBroadcast = _options.FcuDigestDebounce > TimeSpan.Zero
            ? _fcuDirty.Throttle(_options.FcuDigestDebounce, _options.Scheduler)
            : _fcuDirty.AsObservable();

        _d.Add(fcuBroadcast.Subscribe(_ =>
        {
            if (_masterSwitch.IsMaster) BroadcastFcuDigest();
            PublishStatus();
        }));
    }

    public void Dispose()
    {
        _d.Dispose();
        _fcuDirty.OnCompleted();
        _fcuDirty.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    private void OnAircraftChanged(string aircraft)
    {
        var matches = !string.IsNullOrWhiteSpace(aircraft) && _options.AircraftMatcher(aircraft);

        lock (_gate)
        {
            _isFenixActive = matches;
            _localFcu = new();
            _hasLocalFcu = false;
            _masterFcu = null;
            _localBreakers.Clear();
        }
        _breakerEcho.Clear();

        if (!matches)
        {
            _aircraftSubs.Disposable = Disposable.Empty;
            PublishStatus();
            return;
        }

        Log.Information("[FenixA320] Activated Fenix A320 family FCU & circuit breaker sync ({Count} breakers) for {Aircraft}",
            _options.CircuitBreakers.Count, aircraft);

        var subs = new CompositeDisposable();

        // 1. FCU verification streams
        WatchDouble(subs, FenixA320Vars.SpeedManaged, v => UpdateFcu(f => f with { SpdManaged = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.HeadingManaged, v => UpdateFcu(f => f with { HdgManaged = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.AltitudeManaged, v => UpdateFcu(f => f with { AltManaged = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.FcuSpeed, v => UpdateFcu(f => f with { SelectedSpeed = (int)Math.Round(v) }));
        WatchDouble(subs, FenixA320Vars.FcuHeading, v => UpdateFcu(f => f with { SelectedHeading = (int)Math.Round(v) }));
        WatchDouble(subs, FenixA320Vars.FcuAltitude, v => UpdateFcu(f => f with { SelectedAltitude = (int)Math.Round(v) }));
        WatchDouble(subs, FenixA320Vars.FcuVs, v => UpdateFcu(f => f with { SelectedVs = (int)Math.Round(v) }));
        WatchDouble(subs, FenixA320Vars.FcuTrkFpaMode, v => UpdateFcu(f => f with { TrkFpaMode = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.FcuAltitudeScale, v => UpdateFcu(f => f with { AltStep1000 = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.Ap1Active, v => UpdateFcu(f => f with { Ap1 = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.Ap2Active, v => UpdateFcu(f => f with { Ap2 = v >= 0.5 }));
        WatchDouble(subs, FenixA320Vars.AthrActive, v => UpdateFcu(f => f with { Athr = v >= 0.5 }));

        // 2. Functional Circuit Breaker streams (state-checked, echo-suppressed bidirectional sync)
        foreach (var breakerLVar in _options.CircuitBreakers)
        {
            var captured = breakerLVar;
            WatchDouble(subs, captured, v => OnLocalBreakerChanged(captured, v >= 0.5));
        }

        _aircraftSubs.Disposable = subs;
        PublishStatus();
    }

    private void WatchDouble(CompositeDisposable subs, string lvar, Action<double> onValue)
    {
        subs.Add(_sim.Stream(lvar, "Number").Subscribe(raw =>
        {
            if (StateValueComparer.TryToDouble(raw, out var d))
                onValue(d);
        }));
    }

    private void UpdateFcu(Func<FcuState, FcuState> transform)
    {
        bool changed;
        lock (_gate)
        {
            if (!_isFenixActive) return;
            var next = transform(_localFcu);
            changed = !_hasLocalFcu || !next.Equals(_localFcu);
            _localFcu = next;
            _hasLocalFcu = true;
        }

        if (changed)
            _fcuDirty.OnNext(Unit.Default);
    }

    private void OnLocalBreakerChanged(string name, bool isPulled)
    {
        bool shouldBroadcast;
        lock (_gate)
        {
            if (!_isFenixActive) return;
            var hadPrev = _localBreakers.TryGetValue(name, out var prev);
            _localBreakers[name] = isPulled;

            // Don't flood network on initial baseline readback of pushed-in breakers
            if (!hadPrev && !isPulled)
            {
                PublishStatusLocked();
                return;
            }

            if (hadPrev && prev == isPulled)
                return;

            shouldBroadcast = _hasConnectedPeers;
        }

        if (shouldBroadcast && !_breakerEcho.ShouldSuppress(name, isPulled ? 1 : 0))
        {
            Log.Debug("[FenixA320] Circuit breaker changed: {Breaker} = {State}", name, isPulled ? "PULLED" : "IN");
            _net.SendAll(new FenixBreakerUpdate(name, isPulled), unreliable: false);
        }

        PublishStatus();
    }

    private void OnRemoteBreakerUpdate(FenixBreakerUpdate pkt)
    {
        ApplyRemoteBreaker(pkt.Name, pkt.IsPulled);
        PublishStatus();
    }

    private void OnRemoteBreakerSnapshot(FenixBreakerSnapshot snap)
    {
        if (_masterSwitch.IsMaster) return;

        var pulledSet = snap.PulledBreakers.ToHashSet(StringComparer.Ordinal);
        string[] allTracked;
        lock (_gate)
        {
            if (!_isFenixActive) return;
            allTracked = _options.CircuitBreakers.ToArray();
        }

        // Apply pulled breakers and reset any locally pulled breakers that Master has pushed in
        foreach (var cb in allTracked)
            ApplyRemoteBreaker(cb, pulledSet.Contains(cb));

        PublishStatus();
    }

    private void ApplyRemoteBreaker(string name, bool desiredPulled)
    {
        lock (_gate)
        {
            if (!_isFenixActive) return;
            if (_localBreakers.TryGetValue(name, out var localPulled) && localPulled == desiredPulled)
                return; // Pre-apply state check -> already in desired state!
        }

        var numVal = desiredPulled ? 1 : 0;
        _breakerEcho.ExpectValue(name, numVal);
        _sim.Execute($"{numVal} (>{name})");
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        var hasNewPeer = false;
        lock (_gate)
        {
            var ids = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in ids)
            {
                if (_knownPeers.Add(id)) hasNewPeer = true;
            }

            _knownPeers.RemoveWhere(id => !ids.Contains(id));
            _hasConnectedPeers = _knownPeers.Count > 0;
        }

        if (hasNewPeer && _masterSwitch.IsMaster)
            BroadcastMasterSnapshots();
    }

    private void OnRoleChanged()
    {
        if (_masterSwitch.IsMaster)
            BroadcastMasterSnapshots();

        PublishStatus();
    }

    private void BroadcastMasterSnapshots()
    {
        BroadcastFcuDigest();

        string[] pulled;
        lock (_gate)
        {
            if (!_isFenixActive || !_hasConnectedPeers) return;
            pulled = _localBreakers.Where(kv => kv.Value).Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        }

        _net.SendAll(new FenixBreakerSnapshot(pulled), unreliable: false);
    }

    private void BroadcastFcuDigest()
    {
        FenixFcuDigest? digest = null;
        lock (_gate)
        {
            if (_isFenixActive && _hasConnectedPeers && _hasLocalFcu)
                digest = _localFcu.ToDigest();
        }

        if (digest is not null)
            _net.SendAll(digest, unreliable: false);
    }

    private void OnRemoteFcuDigest(FenixFcuDigest digest)
    {
        lock (_gate)
        {
            if (!_isFenixActive || _masterSwitch.IsMaster) return;
            _masterFcu = digest;
        }

        PublishStatus();
    }

    private void PublishStatus()
    {
        FenixA320Status status;
        lock (_gate) status = ComputeStatusLocked();
        _status.OnNext(status);
    }

    private void PublishStatusLocked()
    {
        var status = ComputeStatusLocked();
        _status.OnNext(status);
    }

    private FenixA320Status ComputeStatusLocked()
    {
        if (!_isFenixActive) return FenixA320Status.Inactive;

        var pulledCount = _localBreakers.Values.Count(v => v);
        var trackedCount = _options.CircuitBreakers.Count;

        if (_masterSwitch.IsMaster)
            return new(true, true, pulledCount, trackedCount, null);

        var mismatch = EvaluateFcuMismatchLocked();
        return new(true, mismatch is null, pulledCount, trackedCount, mismatch);
    }

    private string? EvaluateFcuMismatchLocked()
    {
        if (_masterFcu is null || !_hasLocalFcu) return null;

        var m = _masterFcu;
        var l = _localFcu;

        if (m.SpdManaged != l.SpdManaged) return $"FCU SPD mode mismatch (Master: {(m.SpdManaged ? "Managed" : "Selected")})";
        if (m.HdgManaged != l.HdgManaged) return $"FCU HDG mode mismatch (Master: {(m.HdgManaged ? "Managed" : "Selected")})";
        if (m.AltManaged != l.AltManaged) return $"FCU ALT mode mismatch (Master: {(m.AltManaged ? "Managed" : "Selected")})";
        if (m.TrkFpaMode != l.TrkFpaMode) return $"FCU mode mismatch (Master: {(m.TrkFpaMode ? "TRK/FPA" : "HDG/VS")})";
        if (m.AltStep1000 != l.AltStep1000) return $"FCU ALT step mismatch (Master: {(m.AltStep1000 ? "1000" : "100")})";
        if (m.Ap1 != l.Ap1 || m.Ap2 != l.Ap2 || m.Athr != l.Athr)
            return $"FCU engagement mismatch (Master AP1={B(m.Ap1)} AP2={B(m.Ap2)} A/THR={B(m.Athr)})";
        if (!m.SpdManaged && m.SelectedSpeed != l.SelectedSpeed)
            return $"FCU SPD target mismatch (Master: {m.SelectedSpeed}, Local: {l.SelectedSpeed})";
        if (!m.HdgManaged && m.SelectedHeading != l.SelectedHeading)
            return $"FCU HDG target mismatch (Master: {m.SelectedHeading:000}, Local: {l.SelectedHeading:000})";
        if (m.SelectedAltitude != l.SelectedAltitude)
            return $"FCU ALT target mismatch (Master: {m.SelectedAltitude}, Local: {l.SelectedAltitude})";

        return null;

        static string B(bool v) => v ? "ON" : "OFF";
    }

    private readonly record struct FcuState(
        bool SpdManaged,
        bool HdgManaged,
        bool AltManaged,
        bool TrkFpaMode,
        bool AltStep1000,
        bool Ap1,
        bool Ap2,
        bool Athr,
        int SelectedSpeed,
        int SelectedHeading,
        int SelectedAltitude,
        int SelectedVs)
    {
        public FenixFcuDigest ToDigest() => new(
            SpdManaged, HdgManaged, AltManaged, TrkFpaMode, AltStep1000,
            Ap1, Ap2, Athr, SelectedSpeed, SelectedHeading, SelectedAltitude, SelectedVs);
    }

    internal sealed record FenixFcuDigest(
        bool SpdManaged,
        bool HdgManaged,
        bool AltManaged,
        bool TrkFpaMode,
        bool AltStep1000,
        bool Ap1,
        bool Ap2,
        bool Athr,
        int SelectedSpeed,
        int SelectedHeading,
        int SelectedAltitude,
        int SelectedVs)
    {
        public sealed class Codec : IPacketCodec<FenixFcuDigest>
        {
            public void Encode(FenixFcuDigest p, BinaryWriter bw)
            {
                byte flags = 0;
                if (p.SpdManaged) flags |= 1 << 0;
                if (p.HdgManaged) flags |= 1 << 1;
                if (p.AltManaged) flags |= 1 << 2;
                if (p.TrkFpaMode) flags |= 1 << 3;
                if (p.AltStep1000) flags |= 1 << 4;
                if (p.Ap1) flags |= 1 << 5;
                if (p.Ap2) flags |= 1 << 6;
                if (p.Athr) flags |= 1 << 7;

                bw.Write(flags);
                bw.Write(p.SelectedSpeed);
                bw.Write(p.SelectedHeading);
                bw.Write(p.SelectedAltitude);
                bw.Write(p.SelectedVs);
            }

            public FenixFcuDigest Decode(BinaryReader br)
            {
                var flags = br.ReadByte();
                return new(
                    SpdManaged: (flags & (1 << 0)) != 0,
                    HdgManaged: (flags & (1 << 1)) != 0,
                    AltManaged: (flags & (1 << 2)) != 0,
                    TrkFpaMode: (flags & (1 << 3)) != 0,
                    AltStep1000: (flags & (1 << 4)) != 0,
                    Ap1: (flags & (1 << 5)) != 0,
                    Ap2: (flags & (1 << 6)) != 0,
                    Athr: (flags & (1 << 7)) != 0,
                    SelectedSpeed: br.ReadInt32(),
                    SelectedHeading: br.ReadInt32(),
                    SelectedAltitude: br.ReadInt32(),
                    SelectedVs: br.ReadInt32());
            }
        }
    }

    internal sealed record FenixBreakerUpdate(string Name, bool IsPulled)
    {
        public sealed class Codec : IPacketCodec<FenixBreakerUpdate>
        {
            public void Encode(FenixBreakerUpdate p, BinaryWriter bw)
            {
                bw.Write(p.Name);
                bw.Write(p.IsPulled);
            }

            public FenixBreakerUpdate Decode(BinaryReader br) => new(br.ReadString(), br.ReadBoolean());
        }
    }

    internal sealed record FenixBreakerSnapshot(string[] PulledBreakers)
    {
        public sealed class Codec : IPacketCodec<FenixBreakerSnapshot>
        {
            public void Encode(FenixBreakerSnapshot p, BinaryWriter bw)
            {
                bw.Write(p.PulledBreakers.Length);
                foreach (var cb in p.PulledBreakers) bw.Write(cb);
            }

            public FenixBreakerSnapshot Decode(BinaryReader br)
            {
                var count = br.ReadInt32();
                var arr = new string[count];
                for (var i = 0; i < count; i++) arr[i] = br.ReadString();
                return new(arr);
            }
        }
    }
}
