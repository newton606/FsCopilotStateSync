namespace FsCopilot.Simulation.IniBuilds;

using Connection;
using Network;

public static class IniA350Vars
{
    // Core FCU Managed / Selected indicators & target LVars (verified from inibuilds-A350.wasm)
    public const string AirspeedManaged = "L:INI_FCU_SPD_DOT";
    public const string HeadingManaged = "L:INI_FCU_HDG_DOT";
    public const string AltitudeManaged = "L:INI_FCU_ALT_DOT";
    public const string FcuSelectedSpeed = "L:INI_AIRSPEED_DIAL";
    public const string FcuSelectedHeading = "L:INI_HEADING_DIAL";
    public const string FcuSelectedAltitude = "L:INI_ALTITUDE_DIAL";
    public const string FcuSelectedVs = "L:INI_VVI_DIAL";
    public const string FcuAltitudeStep = "L:INI_ALTITUDE_STATE";
    public const string FcuHdgTrkMode = "L:INI_FPA";
    public const string Ap1Active = "L:INI_AP1_ON";
    public const string Ap2Active = "L:INI_AP2_ON";
    public const string AthrActive = "L:INI_ATHR_LIGHT";

    // ECAM / Electronic Checklist (C/L) & OIS Display context (verified from A350_Interior.behavior.xml)
    public const string EcamPage = "L:INI_ECAM_ACTIVE_PAGE";
    public const string EcamChecklistOpen = "L:INI_ECAM_CHECKLIST_LEFT";
    public const string OisPage = "L:INI_OIS_AVNCS_EFB_LEFT";

    // Real Slave OIS GSX auto-integration conflict-guard LVars (verified from inibuilds-aircraft-a350/html_ui)
    public const string OisGsxIntegEnabled = "L:INI_GSX_INTEG_ENABLED";
    public const string OisAutoGsxBoarding = "L:INI_GSX_BOARDING_REFUEL";
    public const string OisAutoGsxRefuel = "L:INI_GSX_REFUELING_AUTO";
    public const string OisAutoGsxCatering = "L:INI_GSX_CATERING_AUTO";
    public const string OisAutoGsxDeboarding = "L:INI_GSX_DEBOARDING_AUTO";
    public const string OisAutoGsxPushback = "L:INI_GSX_PUSHBACK_AUTO";
    public const string OisAutoGsxJetways = "L:INI_GSX_JETWAYS_AUTO";
    public const string OisAutoGsxChocks = "L:INI_GSX_CHOCKS_AUTO";
    public const string OisAutoGsxGpu = "L:INI_GSX_GPU_AUTO";

    public static readonly string[] SlaveOisGuardVars =
    [
        OisGsxIntegEnabled,
        OisAutoGsxBoarding,
        OisAutoGsxRefuel,
        OisAutoGsxCatering,
        OisAutoGsxDeboarding,
        OisAutoGsxPushback,
        OisAutoGsxJetways,
        OisAutoGsxChocks,
        OisAutoGsxGpu
    ];
}

public sealed record IniA350SyncOptions
{
    public static readonly IniA350SyncOptions Default = new();

    public Func<string, bool> AircraftMatcher { get; init; } = name =>
        name.Equals("A350", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A350", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("350-900", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("350-1000", StringComparison.OrdinalIgnoreCase);

    public TimeSpan FcuDigestDebounce { get; init; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Optional RPN expression executed on Slave if Master opens the ECAM Electronic Checklist
    /// while Slave is viewing another SD synoptic page.
    /// </summary>
    public string? SlaveOpenEcamChecklistExpression { get; init; }

    public IScheduler Scheduler { get; init; } = DefaultScheduler.Instance;
}

public sealed record IniA350Status(
    bool IsA350Active,
    bool FcuInSync,
    bool EcamInSync,
    string? MismatchSummary)
{
    public static readonly IniA350Status Inactive = new(false, true, true, null);
}

/// <summary>
/// Provides iniBuilds A350-specific state verification and Slave conflict guards:
///   1. Verifies FCU managed vs selected modes (SPD/HDG/ALT/VS, HDG-VS vs TRK-FPA, 100/1000 ALT step, AP1/AP2/ATHR)
///      between Master and Slave so classic Airbus managed/selected divergences are surfaced immediately.
///   2. Tracks ECAM synoptic / Electronic Checklist (C/L) and OIS page context from Master to Slave.
///   3. Disables Slave's independent OIS auto-GSX loading flags while connected and restores them on disconnect/TakeControl.
/// </summary>
public sealed class IniA350SyncService : IDisposable
{
    private readonly ISimClient _sim;
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly IniA350SyncOptions _options;
    private readonly CompositeDisposable _d = new();
    private readonly SerialDisposable _aircraftSubs = new();
    private readonly Subject<Unit> _fcuDirty = new();
    private readonly BehaviorSubject<IniA350Status> _status = new(IniA350Status.Inactive);
    private readonly Lock _gate = new();

    private readonly HashSet<string> _knownPeers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _savedOisGuards = new(StringComparer.Ordinal);

    private bool _isA350Active;
    private bool _hasConnectedPeers;
    private bool _slaveOisGuardsApplied;

    private FcuState _localFcu = new();
    private bool _hasLocalFcu;
    private IniA350FcuDigest? _masterFcu;

    private int _localEcamPage;
    private bool _localEcamClOpen;
    private int _localOisPage;
    private bool _hasLocalEcamState;
    private IniA350DisplayContext? _masterContext;

    public IObservable<IniA350Status> Status => _status.AsObservable();
    public IniA350Status CurrentStatus => _status.Value;

    public IniA350SyncService(ISimClient sim, INetwork net, MasterSwitch masterSwitch)
        : this(sim, net, masterSwitch, IniA350SyncOptions.Default)
    {
    }

    public IniA350SyncService(
        ISimClient sim,
        INetwork net,
        MasterSwitch masterSwitch,
        IniA350SyncOptions options)
    {
        _sim = sim;
        _net = net;
        _masterSwitch = masterSwitch;
        _options = options;

        _net.RegisterPacket<IniA350FcuDigest, IniA350FcuDigest.Codec>();
        _net.RegisterPacket<IniA350DisplayContext, IniA350DisplayContext.Codec>();

        _d.Add(_aircraftSubs);
        _d.Add(_sim.Aircraft.Subscribe(OnAircraftChanged));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => OnRoleOrConnectionChanged()));
        _d.Add(_net.Stream<IniA350FcuDigest>().Subscribe(OnRemoteFcuDigest));
        _d.Add(_net.Stream<IniA350DisplayContext>().Subscribe(OnRemoteDisplayContext));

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
        RestoreSlaveOisGuards();
        _d.Dispose();
        _fcuDirty.OnCompleted();
        _fcuDirty.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    private void OnAircraftChanged(string aircraft)
    {
        var matches = !string.IsNullOrWhiteSpace(aircraft) && _options.AircraftMatcher(aircraft);

        if (!matches)
            RestoreSlaveOisGuards();

        lock (_gate)
        {
            _isA350Active = matches;
            _localFcu = new();
            _hasLocalFcu = false;
            _masterFcu = null;
            _hasLocalEcamState = false;
            _localEcamPage = 0;
            _localEcamClOpen = false;
            _localOisPage = 0;
            _masterContext = null;
            _savedOisGuards.Clear();
        }

        if (!matches)
        {
            _aircraftSubs.Disposable = Disposable.Empty;
            PublishStatus();
            return;
        }

        Log.Information("[IniA350] Activated iniBuilds A350 FCU/ECAM/OIS verification for {Aircraft}", aircraft);

        var subs = new CompositeDisposable();

        // FCU managed/selected modes & targets
        WatchDouble(subs, IniA350Vars.AirspeedManaged, v => UpdateFcu(f => f with { SpdManaged = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.HeadingManaged, v => UpdateFcu(f => f with { HdgManaged = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.AltitudeManaged, v => UpdateFcu(f => f with { AltManaged = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.FcuSelectedSpeed, v => UpdateFcu(f => f with { SelectedSpeed = (int)Math.Round(v) }));
        WatchDouble(subs, IniA350Vars.FcuSelectedHeading, v => UpdateFcu(f => f with { SelectedHeading = (int)Math.Round(v) }));
        WatchDouble(subs, IniA350Vars.FcuSelectedAltitude, v => UpdateFcu(f => f with { SelectedAltitude = (int)Math.Round(v) }));
        WatchDouble(subs, IniA350Vars.FcuSelectedVs, v => UpdateFcu(f => f with { SelectedVs = (int)Math.Round(v) }));
        WatchDouble(subs, IniA350Vars.FcuAltitudeStep, v => UpdateFcu(f => f with { AltStep1000 = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.FcuHdgTrkMode, v => UpdateFcu(f => f with { TrkFpaMode = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.Ap1Active, v => UpdateFcu(f => f with { Ap1 = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.Ap2Active, v => UpdateFcu(f => f with { Ap2 = v >= 0.5 }));
        WatchDouble(subs, IniA350Vars.AthrActive, v => UpdateFcu(f => f with { Athr = v >= 0.5 }));

        // ECAM / Checklist / OIS display context
        WatchDouble(subs, IniA350Vars.EcamPage, v => UpdateDisplayContext(ecamPage: (int)Math.Round(v)));
        WatchDouble(subs, IniA350Vars.EcamChecklistOpen, v => UpdateDisplayContext(ecamClOpen: v >= 0.5));
        WatchDouble(subs, IniA350Vars.OisPage, v => UpdateDisplayContext(oisPage: (int)Math.Round(v)));

        // Save initial OIS auto-GSX flags for clean restore
        foreach (var guardVar in IniA350Vars.SlaveOisGuardVars)
        {
            var captured = guardVar;
            WatchDouble(subs, captured, v =>
            {
                lock (_gate)
                {
                    if (!_slaveOisGuardsApplied)
                        _savedOisGuards[captured] = v;
                }
            });
        }

        _aircraftSubs.Disposable = subs;
        OnRoleOrConnectionChanged();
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
            if (!_isA350Active) return;
            var next = transform(_localFcu);
            changed = !_hasLocalFcu || !next.Equals(_localFcu);
            _localFcu = next;
            _hasLocalFcu = true;
        }

        if (changed)
            _fcuDirty.OnNext(Unit.Default);
    }

    private void UpdateDisplayContext(int? ecamPage = null, bool? ecamClOpen = null, int? oisPage = null)
    {
        IniA350DisplayContext? toBroadcast = null;
        lock (_gate)
        {
            if (!_isA350Active) return;
            var nextPage = ecamPage ?? _localEcamPage;
            var nextCl = ecamClOpen ?? _localEcamClOpen;
            var nextOis = oisPage ?? _localOisPage;

            if (_hasLocalEcamState &&
                nextPage == _localEcamPage &&
                nextCl == _localEcamClOpen &&
                nextOis == _localOisPage)
            {
                return;
            }

            _hasLocalEcamState = true;
            _localEcamPage = nextPage;
            _localEcamClOpen = nextCl;
            _localOisPage = nextOis;

            if (_masterSwitch.IsMaster && _hasConnectedPeers)
                toBroadcast = new(nextPage, nextCl, nextOis);
        }

        if (toBroadcast is not null)
            _net.SendAll(toBroadcast, unreliable: false);

        PublishStatus();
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

        OnRoleOrConnectionChanged();

        if (hasNewPeer && _masterSwitch.IsMaster)
            BroadcastAllMasterState();
    }

    private void OnRoleOrConnectionChanged()
    {
        bool shouldApplyGuards;
        bool currentlyApplied;
        lock (_gate)
        {
            shouldApplyGuards = _isA350Active && _hasConnectedPeers && !_masterSwitch.IsMaster;
            currentlyApplied = _slaveOisGuardsApplied;
        }

        if (shouldApplyGuards && !currentlyApplied)
            ApplySlaveOisGuards();
        else if (!shouldApplyGuards && currentlyApplied)
            RestoreSlaveOisGuards();

        if (_masterSwitch.IsMaster)
            BroadcastAllMasterState();

        PublishStatus();
    }

    private void ApplySlaveOisGuards()
    {
        lock (_gate)
        {
            if (_slaveOisGuardsApplied) return;
            _slaveOisGuardsApplied = true;
        }

        Log.Information("[IniA350] Applying Slave OIS auto-GSX guards");
        foreach (var guardVar in IniA350Vars.SlaveOisGuardVars)
            _sim.Set(guardVar, "Number", [0.0]);
    }

    private void RestoreSlaveOisGuards()
    {
        KeyValuePair<string, double>[] toRestore;
        lock (_gate)
        {
            if (!_slaveOisGuardsApplied) return;
            _slaveOisGuardsApplied = false;
            toRestore = _savedOisGuards.ToArray();
        }

        if (toRestore.Length == 0) return;

        Log.Information("[IniA350] Restoring Slave OIS auto-GSX flags ({Count} vars)", toRestore.Length);
        foreach (var (name, value) in toRestore)
            _sim.Set(name, "Number", [value]);
    }

    private void BroadcastAllMasterState()
    {
        BroadcastFcuDigest();

        IniA350DisplayContext? ctx = null;
        lock (_gate)
        {
            if (_isA350Active && _hasConnectedPeers && _hasLocalEcamState)
                ctx = new(_localEcamPage, _localEcamClOpen, _localOisPage);
        }

        if (ctx is not null)
            _net.SendAll(ctx, unreliable: false);
    }

    private void BroadcastFcuDigest()
    {
        IniA350FcuDigest? digest = null;
        lock (_gate)
        {
            if (_isA350Active && _hasConnectedPeers && _hasLocalFcu)
                digest = _localFcu.ToDigest();
        }

        if (digest is not null)
            _net.SendAll(digest, unreliable: false);
    }

    private void OnRemoteFcuDigest(IniA350FcuDigest digest)
    {
        lock (_gate)
        {
            if (!_isA350Active || _masterSwitch.IsMaster) return;
            _masterFcu = digest;
        }

        PublishStatus();
    }

    private void OnRemoteDisplayContext(IniA350DisplayContext ctx)
    {
        bool shouldAlignEcam;
        lock (_gate)
        {
            if (!_isA350Active || _masterSwitch.IsMaster) return;
            _masterContext = ctx;
            shouldAlignEcam = ctx.EcamChecklistOpen &&
                              (!_hasLocalEcamState || !_localEcamClOpen) &&
                              !string.IsNullOrWhiteSpace(_options.SlaveOpenEcamChecklistExpression);
        }

        if (shouldAlignEcam)
        {
            Log.Debug("[IniA350] Master opened ECAM Checklist; aligning Slave ECAM");
            _sim.Execute(_options.SlaveOpenEcamChecklistExpression!);
        }

        PublishStatus();
    }

    private void PublishStatus()
    {
        IniA350Status status;
        lock (_gate)
        {
            if (!_isA350Active)
            {
                status = IniA350Status.Inactive;
            }
            else if (_masterSwitch.IsMaster)
            {
                status = new(true, true, true, null);
            }
            else
            {
                var fcuMismatch = EvaluateFcuMismatchLocked();
                var fcuInSync = fcuMismatch is null;

                var ecamInSync = _masterContext is null ||
                                 !_hasLocalEcamState ||
                                 _masterContext.EcamChecklistOpen == _localEcamClOpen;

                var mismatch = fcuMismatch;
                if (mismatch is null && !ecamInSync)
                {
                    mismatch = _masterContext!.EcamChecklistOpen
                        ? "ECAM Checklist open on Master (open C/L on SD)"
                        : "ECAM Checklist closed on Master";
                }

                status = new(true, fcuInSync, ecamInSync, mismatch);
            }
        }

        _status.OnNext(status);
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
        public IniA350FcuDigest ToDigest() => new(
            SpdManaged, HdgManaged, AltManaged, TrkFpaMode, AltStep1000,
            Ap1, Ap2, Athr, SelectedSpeed, SelectedHeading, SelectedAltitude, SelectedVs);
    }

    internal sealed record IniA350FcuDigest(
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
        public sealed class Codec : IPacketCodec<IniA350FcuDigest>
        {
            public void Encode(IniA350FcuDigest p, BinaryWriter bw)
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

            public IniA350FcuDigest Decode(BinaryReader br)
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

    internal sealed record IniA350DisplayContext(int EcamPage, bool EcamChecklistOpen, int OisPage)
    {
        public sealed class Codec : IPacketCodec<IniA350DisplayContext>
        {
            public void Encode(IniA350DisplayContext p, BinaryWriter bw)
            {
                bw.Write(p.EcamPage);
                bw.Write(p.EcamChecklistOpen);
                bw.Write(p.OisPage);
            }

            public IniA350DisplayContext Decode(BinaryReader br) =>
                new(br.ReadInt32(), br.ReadBoolean(), br.ReadInt32());
        }
    }
}
