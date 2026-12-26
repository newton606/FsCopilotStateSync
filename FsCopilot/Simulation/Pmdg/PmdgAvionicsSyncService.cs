namespace FsCopilot.Simulation.Pmdg;

using Connection;
using Network;

public sealed record PmdgSyncOptions
{
    public static readonly PmdgSyncOptions Default = new();

    public Func<string, bool> AircraftMatcher { get; init; } = name =>
        name.Contains("PMDG", StringComparison.OrdinalIgnoreCase) &&
        name.Contains("777", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Debounce window before Master broadcasts a CDU digest (avoids mid-typing noise).
    /// </summary>
    public TimeSpan CduDigestDebounce { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Optional LVar tracking whether the Electronic Checklist (ECL) synoptic page is active on the MFD.
    /// When set and readable, Master broadcasts ECL open/display state so Slave verifies ECL context.
    /// </summary>
    public string EclActiveLVar { get; init; } = "L:PMDG_777_ECL_ACTIVE";

    /// <summary>
    /// Optional RPN expression executed on Slave when Master opens ECL and Slave is not viewing ECL.
    /// Default is null (verify & alert only unless explicitly configured with PMDG custom K-event).
    /// </summary>
    public string? SlaveOpenEclExpression { get; init; }

    public IScheduler Scheduler { get; init; } = DefaultScheduler.Instance;
}

public enum PmdgCduSyncState
{
    Unknown,
    InSync,
    PageMismatch,
    ContentMismatch,
    LocalBroadcastMissing
}

public sealed record PmdgAvionicsStatus(
    bool IsPmdg777Active,
    bool LocalCduBroadcastDetected,
    bool AllCdusInSync,
    bool EclInSync,
    string? MismatchSummary)
{
    public static readonly PmdgAvionicsStatus Inactive = new(false, false, true, true, null);
}

/// <summary>
/// Provides state-verified avionics monitoring for the PMDG 777:
///   1. Reads official PMDG_777X_CDU_0/1/2 SimConnect Client Data Areas (when EnableCDUBroadcast is on)
///      and compares Master vs Slave CDU page titles, scratchpads, and full 24x14 screen hashes.
///   2. Tracks PMDG 777 Electronic Checklist (ECL) open/context state so Slave detects (and can align)
///      MFD checklist display mismatches instead of applying manual ECL inputs on the wrong page.
/// </summary>
public sealed class PmdgAvionicsSyncService : IDisposable
{
    private readonly ISimClient _sim;
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly PmdgSyncOptions _options;
    private readonly CompositeDisposable _d = new();
    private readonly SerialDisposable _aircraftSubs = new();
    private readonly BehaviorSubject<PmdgAvionicsStatus> _status = new(PmdgAvionicsStatus.Inactive);
    private readonly Lock _gate = new();

    private readonly Dictionary<int, PmdgCduSnapshot> _localCdus = new();
    private readonly Dictionary<int, PmdgCduDigest> _masterCdus = new();
    private readonly Dictionary<int, PmdgCduSyncState> _cduStates = new();
    private readonly HashSet<string> _knownPeers = new(StringComparer.Ordinal);

    private bool _isPmdg777Active;
    private bool _hasConnectedPeers;
    private bool _localEclOpen;
    private bool _hasLocalEclState;
    private bool? _masterEclOpen;

    public IObservable<PmdgAvionicsStatus> Status => _status.AsObservable();
    public PmdgAvionicsStatus CurrentStatus => _status.Value;

    public PmdgAvionicsSyncService(ISimClient sim, INetwork net, MasterSwitch masterSwitch)
        : this(sim, net, masterSwitch, PmdgSyncOptions.Default)
    {
    }

    public PmdgAvionicsSyncService(
        ISimClient sim,
        INetwork net,
        MasterSwitch masterSwitch,
        PmdgSyncOptions options)
    {
        _sim = sim;
        _net = net;
        _masterSwitch = masterSwitch;
        _options = options;

        _net.RegisterPacket<PmdgCduDigest, PmdgCduDigest.Codec>();
        _net.RegisterPacket<PmdgEclStatePacket, PmdgEclStatePacket.Codec>();

        _d.Add(_aircraftSubs);
        _d.Add(_sim.Aircraft.Subscribe(OnAircraftChanged));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => OnRoleChanged()));
        _d.Add(_net.Stream<PmdgCduDigest>().Subscribe(OnRemoteCduDigest));
        _d.Add(_net.Stream<PmdgEclStatePacket>().Subscribe(OnRemoteEclState));
    }

    public void Dispose()
    {
        _d.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    private void OnAircraftChanged(string aircraft)
    {
        var matches = !string.IsNullOrWhiteSpace(aircraft) && _options.AircraftMatcher(aircraft);

        lock (_gate)
        {
            _isPmdg777Active = matches;
            _localCdus.Clear();
            _masterCdus.Clear();
            _cduStates.Clear();
            _hasLocalEclState = false;
            _localEclOpen = false;
            _masterEclOpen = null;
        }

        if (!matches)
        {
            _aircraftSubs.Disposable = Disposable.Empty;
            PublishStatus();
            return;
        }

        Log.Information("[PMDG777] Activated PMDG 777 CDU/ECL state verification for {Aircraft}", aircraft);

        var subs = new CompositeDisposable();

        for (var i = 0; i < PmdgCduScreen.AreaNames.Length; i++)
        {
            var cduIdx = i;
            var areaName = PmdgCduScreen.AreaNames[i];

            var cduStream = _sim.StreamClientData<PmdgCduRawScreen>(areaName)
                .Select(raw => PmdgCduScreen.Parse(cduIdx, in raw))
                .DistinctUntilChanged(s => s.ScreenHash);

            if (_options.CduDigestDebounce > TimeSpan.Zero)
                cduStream = cduStream.Throttle(_options.CduDigestDebounce, _options.Scheduler);

            subs.Add(cduStream.Subscribe(OnLocalCduUpdated));
        }

        if (!string.IsNullOrWhiteSpace(_options.EclActiveLVar))
        {
            subs.Add(_sim.Stream(_options.EclActiveLVar, "Number").Subscribe(raw =>
            {
                if (!StateValueComparer.TryToDouble(raw, out var v)) return;
                OnLocalEclChanged(v >= 0.5);
            }));
        }

        _aircraftSubs.Disposable = subs;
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

        if (hasNewPeer && _masterSwitch.IsMaster)
            BroadcastAllMasterSnapshots();
    }

    private void OnRoleChanged()
    {
        if (_masterSwitch.IsMaster)
            BroadcastAllMasterSnapshots();

        ReevaluateAllStates();
        PublishStatus();
    }

    private void OnLocalCduUpdated(PmdgCduSnapshot snapshot)
    {
        bool shouldBroadcast;
        lock (_gate)
        {
            if (!_isPmdg777Active) return;
            _localCdus[snapshot.CduIndex] = snapshot;
            shouldBroadcast = _masterSwitch.IsMaster && _hasConnectedPeers;
        }

        if (shouldBroadcast)
            SendCduDigest(snapshot);

        ReevaluateCdu(snapshot.CduIndex);
        PublishStatus();
    }

    private void OnRemoteCduDigest(PmdgCduDigest digest)
    {
        lock (_gate)
        {
            if (!_isPmdg777Active || _masterSwitch.IsMaster) return;
            _masterCdus[digest.CduIndex] = digest;
        }

        ReevaluateCdu(digest.CduIndex);
        PublishStatus();
    }

    private void OnLocalEclChanged(bool isOpen)
    {
        bool shouldBroadcast;
        lock (_gate)
        {
            if (!_isPmdg777Active) return;
            if (_hasLocalEclState && _localEclOpen == isOpen) return;

            _hasLocalEclState = true;
            _localEclOpen = isOpen;
            shouldBroadcast = _masterSwitch.IsMaster && _hasConnectedPeers;
        }

        if (shouldBroadcast)
            _net.SendAll(new PmdgEclStatePacket(isOpen), unreliable: false);

        PublishStatus();
    }

    private void OnRemoteEclState(PmdgEclStatePacket pkt)
    {
        bool shouldAlignSlave;
        lock (_gate)
        {
            if (!_isPmdg777Active || _masterSwitch.IsMaster) return;
            _masterEclOpen = pkt.EclOpen;
            shouldAlignSlave = pkt.EclOpen &&
                               (!_hasLocalEclState || !_localEclOpen) &&
                               !string.IsNullOrWhiteSpace(_options.SlaveOpenEclExpression);
        }

        if (shouldAlignSlave)
        {
            Log.Debug("[PMDG777] Master opened ECL; aligning Slave MFD to ECL");
            _sim.Execute(_options.SlaveOpenEclExpression!);
        }

        PublishStatus();
    }

    private void BroadcastAllMasterSnapshots()
    {
        PmdgCduSnapshot[] cdus;
        bool? eclOpen = null;

        lock (_gate)
        {
            if (!_isPmdg777Active || !_hasConnectedPeers) return;
            cdus = _localCdus.Values.ToArray();
            if (_hasLocalEclState) eclOpen = _localEclOpen;
        }

        foreach (var cdu in cdus)
            SendCduDigest(cdu);

        if (eclOpen.HasValue)
            _net.SendAll(new PmdgEclStatePacket(eclOpen.Value), unreliable: false);
    }

    private void SendCduDigest(PmdgCduSnapshot s)
    {
        _net.SendAll(new PmdgCduDigest(s.CduIndex, s.Powered, s.PageTitle, s.Scratchpad, s.ScreenHash), unreliable: false);
    }

    private void ReevaluateAllStates()
    {
        int[] indices;
        lock (_gate)
            indices = _masterCdus.Keys.Union(_localCdus.Keys).ToArray();

        foreach (var idx in indices)
            ReevaluateCdu(idx);
    }

    private void ReevaluateCdu(int cduIndex)
    {
        lock (_gate)
        {
            if (_masterSwitch.IsMaster)
            {
                _cduStates[cduIndex] = PmdgCduSyncState.InSync;
                return;
            }

            if (!_masterCdus.TryGetValue(cduIndex, out var master))
            {
                _cduStates[cduIndex] = PmdgCduSyncState.Unknown;
                return;
            }

            if (!_localCdus.TryGetValue(cduIndex, out var local))
            {
                _cduStates[cduIndex] = PmdgCduSyncState.LocalBroadcastMissing;
                return;
            }

            if (local.Powered == master.Powered && local.ScreenHash == master.ScreenHash)
            {
                _cduStates[cduIndex] = PmdgCduSyncState.InSync;
                return;
            }

            var samePage = local.Powered == master.Powered &&
                           string.Equals(local.PageTitle, master.PageTitle, StringComparison.Ordinal);

            _cduStates[cduIndex] = samePage
                ? PmdgCduSyncState.ContentMismatch
                : PmdgCduSyncState.PageMismatch;
        }
    }

    private void PublishStatus()
    {
        PmdgAvionicsStatus status;
        lock (_gate)
        {
            if (!_isPmdg777Active)
            {
                status = PmdgAvionicsStatus.Inactive;
            }
            else
            {
                var localBroadcast = _localCdus.Count > 0;
                var allCdusInSync = true;
                string? mismatch = null;

                if (!_masterSwitch.IsMaster)
                {
                    foreach (var (idx, state) in _cduStates.OrderBy(k => k.Key))
                    {
                        if (state is PmdgCduSyncState.InSync or PmdgCduSyncState.Unknown)
                            continue;

                        allCdusInSync = false;
                        var label = PmdgCduScreen.GetCduLabel(idx);
                        var master = _masterCdus[idx];
                        _localCdus.TryGetValue(idx, out var local);

                        mismatch = state switch
                        {
                            PmdgCduSyncState.LocalBroadcastMissing =>
                                $"{label}: Enable EnableCDUBroadcast in 777_Options.ini",
                            PmdgCduSyncState.PageMismatch =>
                                $"{label} page mismatch (Master: '{master.PageTitle}', Local: '{local?.PageTitle ?? "OFF"}')",
                            PmdgCduSyncState.ContentMismatch =>
                                $"{label} content differs on '{master.PageTitle}'",
                            _ => mismatch
                        };
                        break;
                    }
                }

                var eclInSync = _masterSwitch.IsMaster ||
                                !_masterEclOpen.HasValue ||
                                !_hasLocalEclState ||
                                _masterEclOpen.Value == _localEclOpen;

                if (!eclInSync && mismatch is null)
                {
                    mismatch = _masterEclOpen == true
                        ? "ECL open on Master (open CHKL page on MFD)"
                        : "ECL closed on Master";
                }

                status = new(true, localBroadcast, allCdusInSync, eclInSync, mismatch);
            }
        }

        _status.OnNext(status);
    }

    internal sealed record PmdgCduDigest(
        int CduIndex,
        bool Powered,
        string PageTitle,
        string Scratchpad,
        ulong ScreenHash)
    {
        public sealed class Codec : IPacketCodec<PmdgCduDigest>
        {
            public void Encode(PmdgCduDigest packet, BinaryWriter bw)
            {
                bw.Write(packet.CduIndex);
                bw.Write(packet.Powered);
                bw.Write(packet.PageTitle);
                bw.Write(packet.Scratchpad);
                bw.Write(packet.ScreenHash);
            }

            public PmdgCduDigest Decode(BinaryReader br) =>
                new(br.ReadInt32(), br.ReadBoolean(), br.ReadString(), br.ReadString(), br.ReadUInt64());
        }
    }

    internal sealed record PmdgEclStatePacket(bool EclOpen)
    {
        public sealed class Codec : IPacketCodec<PmdgEclStatePacket>
        {
            public void Encode(PmdgEclStatePacket packet, BinaryWriter bw) => bw.Write(packet.EclOpen);
            public PmdgEclStatePacket Decode(BinaryReader br) => new(br.ReadBoolean());
        }
    }
}
