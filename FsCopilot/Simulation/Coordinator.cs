namespace FsCopilot.Simulation;

using System.Security.Cryptography;
using Connection;
using Network;

public class Coordinator : IDisposable
{
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly ISimClient _sim;
    private readonly CoordinatorOptions _options;
    private readonly EchoSuppressor _echoSuppressor;
    private readonly CompositeDisposable _d = new();
    private readonly BehaviorSubject<SyncStatus> _syncStatus = new(Simulation.SyncStatus.Empty);
    private readonly Lock _stateLock = new();

    private CompositeDisposable _cSubs = new();
    private readonly HashSet<string> _ignore = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VariableLink> _statefulByName = new(StringComparer.Ordinal);
    private readonly List<VariableLink> _allLinks = [];
    private readonly HashSet<string> _knownPeers = new(StringComparer.Ordinal);

    private string _currentProfileName = string.Empty;
    private bool _hasConnectedPeers;
    private DateTimeOffset _lastSnapshotRequestUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastSnapshotSentUtc = DateTimeOffset.MinValue;
    private int _failedConvergences;
    private bool _isInSync = true;
    private DateTimeOffset? _lastSyncedUtc;

    public IObservable<SyncStatus> SyncStatus => _syncStatus.AsObservable();
    public SyncStatus CurrentSyncStatus => _syncStatus.Value;

    public Coordinator(ISimClient sim, INetwork net, MasterSwitch masterSwitch)
        : this(sim, net, masterSwitch, CoordinatorOptions.Default)
    {
    }

    public Coordinator(ISimClient sim, INetwork net, MasterSwitch masterSwitch, CoordinatorOptions options)
    {
        _net = net;
        _masterSwitch = masterSwitch;
        _sim = sim;
        _options = options;
        _echoSuppressor = new(options.TimeProvider);

        var sw = Stopwatch.StartNew();

        Span<byte> sessionBytes = stackalloc byte[8];
        RandomNumberGenerator.Fill(sessionBytes);
        var sessionId = BitConverter.ToUInt64(sessionBytes);

        net.RegisterPacket<Update, Update.Codec>();
        net.RegisterPacket<Interact, InteractCodec>();
        net.RegisterPacket<StateSnapshotRequest, StateSnapshotRequest.Codec>();
        net.RegisterPacket<StateSnapshot, StateSnapshot.Codec>();
        net.RegisterPacket<StateDigest, StateDigest.Codec>();

        _sim.Register<Physics>();
        _sim.Register<Surfaces>();
        _net.RegisterPacket<Physics, Physics.Codec>();
        _net.RegisterPacket<Surfaces, Surfaces.Codec>();

        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => AddLink((ref Physics physics) =>
        {
            physics.SessionId = sessionId;
            physics.TimeMs = (uint)sw.ElapsedMilliseconds;
        })));

        _d.Add(sim.Aircraft.Take(1).Subscribe(_ => AddLink((ref Surfaces surfaces) =>
        {
            surfaces.SessionId = sessionId;
            surfaces.TimeMs = (uint)sw.ElapsedMilliseconds;
        })));

        _d.Add(_sim.Interactions
            .Where(i => !_ignore.Contains(i.Instrument))
            .Subscribe(interact => _net.SendAll(interact)));
        _d.Add(_net.Stream<Interact>()
            .Subscribe(update => _sim.Set(update)));

        // Peer lifecycle: push/request initial state snapshot when peers connect
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));

        // When role changes to Slave while already connected, request a full state sync
        _d.Add(_masterSwitch.Master
            .DistinctUntilChanged()
            .Where(isMaster => !isMaster)
            .Subscribe(_ =>
            {
                if (_hasConnectedPeers) RequestFullSync(force: true);
            }));

        // Handle snapshot requests (Master responds with full current state)
        _d.Add(_net.Stream<StateSnapshotRequest>()
            .Subscribe(OnSnapshotRequest));

        // Handle incoming full snapshots (Slave applies only mismatched states)
        _d.Add(_net.Stream<StateSnapshot>()
            .Subscribe(OnSnapshotReceived));

        // Handle periodic anti-entropy digests (Slave verifies hash & repairs drift)
        _d.Add(_net.Stream<StateDigest>()
            .Subscribe(OnDigestReceived));

        if (_options.EnablePeriodicReconcile && _options.ReconcileInterval > TimeSpan.Zero)
        {
            _d.Add(Observable.Interval(_options.ReconcileInterval, _options.Scheduler)
                .Subscribe(_ => BroadcastStateDigest()));
        }
    }

    public void Dispose()
    {
        _d.Dispose();
        ResetLinks();
        _syncStatus.OnCompleted();
        _syncStatus.Dispose();
    }

    public void Load(Definitions definitions)
    {
        ResetLinks();

        var groups = definitions
            .GroupBy(d => (d.Get, d.Shared))
            .Select(g => new VariableLink(g.Key.Get, g.Key.Shared, g.ToArray()))
            .ToArray();

        lock (_stateLock)
        {
            _currentProfileName = definitions.Name;
            _failedConvergences = 0;
            _isInSync = true;
            _lastSyncedUtc = null;
            _lastSnapshotRequestUtc = DateTimeOffset.MinValue;
            _lastSnapshotSentUtc = DateTimeOffset.MinValue;

            foreach (var i in definitions.Ignore) _ignore.Add(i);

            foreach (var link in groups)
            {
                _allLinks.Add(link);
                if (link.IsStateful)
                {
                    // Prefer master-owned link if both master & shared exist for the same var
                    if (!_statefulByName.TryGetValue(link.Get, out var existing) || (link.IsMasterOnly && !existing.IsMasterOnly))
                        _statefulByName[link.Get] = link;
                }
            }
        }

        foreach (var link in groups)
            AttachLink(link);

        PublishSyncStatus();

        if (_hasConnectedPeers && !_masterSwitch.IsMaster && !string.IsNullOrEmpty(definitions.Name))
            RequestFullSync(force: true);
    }

    /// <summary>
    /// Requests a full state snapshot from Master (when operating as Slave).
    /// </summary>
    public void RequestFullSync(bool force = false)
    {
        if (_masterSwitch.IsMaster) return;

        string profile;
        var now = _options.TimeProvider.GetUtcNow();
        lock (_stateLock)
        {
            profile = _currentProfileName;
            if (string.IsNullOrEmpty(profile)) return;
            if (!force && now - _lastSnapshotRequestUtc < _options.ReconcileRequestCooldown) return;
            _lastSnapshotRequestUtc = now;
        }

        Log.Debug("[StateSync] Requesting full state snapshot for profile {Profile}", profile);
        _net.SendAll(new StateSnapshotRequest(profile), unreliable: false);
    }

    /// <summary>
    /// Broadcasts Master's current stateful variable snapshot in chunks.
    /// Deduplicates rapid back-to-back triggers (e.g. peer connect + immediate slave snapshot request)
    /// unless force is true.
    /// </summary>
    public void SendFullSnapshot(bool force = false)
    {
        if (!_masterSwitch.IsMaster) return;

        string profile;
        List<StateEntry> entries = [];
        var now = _options.TimeProvider.GetUtcNow();
        lock (_stateLock)
        {
            profile = _currentProfileName;
            if (string.IsNullOrEmpty(profile)) return;
            if (!force && now - _lastSnapshotSentUtc < _options.SnapshotMinInterval)
                return;

            foreach (var link in _statefulByName.Values)
            {
                if (link.TryGetCurrentValue(out var value))
                    entries.Add(new(link.Get, value));
            }

            if (entries.Count == 0) return;
            _lastSnapshotSentUtc = now;
        }

        var chunkSize = Math.Max(1, _options.SnapshotChunkSize);
        var chunkCount = (entries.Count + chunkSize - 1) / chunkSize;

        for (var i = 0; i < chunkCount; i++)
        {
            var chunk = entries.Skip(i * chunkSize).Take(chunkSize).ToArray();
            _net.SendAll(new StateSnapshot(profile, chunk, i, chunkCount), unreliable: false);
        }

        Log.Debug("[StateSync] Sent full state snapshot for {Profile}: {Count} vars in {Chunks} chunk(s)",
            profile, entries.Count, chunkCount);
    }

    private void ResetLinks()
    {
        if (!_cSubs.IsDisposed) _cSubs.Dispose();
        _cSubs = new();
        _echoSuppressor.Clear();

        lock (_stateLock)
        {
            foreach (var link in _allLinks) link.CancelVerification();
            _allLinks.Clear();
            _statefulByName.Clear();
            _ignore.Clear();
        }
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        var hasNewPeer = false;
        lock (_stateLock)
        {
            var currentIds = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in currentIds)
            {
                if (_knownPeers.Add(id)) hasNewPeer = true;
            }

            _knownPeers.RemoveWhere(id => !currentIds.Contains(id));
            _hasConnectedPeers = _knownPeers.Count > 0;
        }

        if (!hasNewPeer) return;

        if (_masterSwitch.IsMaster)
            SendFullSnapshot();
        else
            RequestFullSync(force: true);
    }

    private void OnSnapshotRequest(StateSnapshotRequest req)
    {
        if (!_masterSwitch.IsMaster) return;

        string profile;
        lock (_stateLock) profile = _currentProfileName;

        if (!string.Equals(profile, req.ProfileName, StringComparison.Ordinal))
        {
            Log.Warning("[StateSync] Ignoring snapshot request for mismatched profile {Requested} (local: {Local})",
                req.ProfileName, profile);
            return;
        }

        SendFullSnapshot();
    }

    private void OnSnapshotReceived(StateSnapshot snapshot)
    {
        if (_masterSwitch.IsMaster) return;

        string profile;
        lock (_stateLock) profile = _currentProfileName;

        if (!string.Equals(profile, snapshot.ProfileName, StringComparison.Ordinal))
        {
            Log.Warning("[StateSync] Ignoring snapshot for mismatched profile {Received} (local: {Local})",
                snapshot.ProfileName, profile);
            return;
        }

        var applied = 0;
        var skipped = 0;

        foreach (var entry in snapshot.Entries)
        {
            VariableLink? link;
            lock (_stateLock) _statefulByName.TryGetValue(entry.Name, out link);
            if (link is null) continue;

            if (ApplyRemoteUpdate(link, entry.Value, fromSnapshot: true))
                applied++;
            else
                skipped++;
        }

        Log.Debug("[StateSync] Applied snapshot chunk {Chunk}/{Total} for {Profile}: {Applied} updated, {Skipped} already in sync",
            snapshot.ChunkIndex + 1, snapshot.ChunkCount, profile, applied, skipped);

        if (applied == 0 && snapshot.ChunkCount == 1)
        {
            lock (_stateLock)
            {
                _isInSync = true;
                _lastSyncedUtc = _options.TimeProvider.GetUtcNow();
            }
        }

        PublishSyncStatus();
    }

    private void BroadcastStateDigest()
    {
        if (!_masterSwitch.IsMaster || !_hasConnectedPeers) return;

        var (profile, hash, count) = ComputeLocalDigest();
        if (string.IsNullOrEmpty(profile) || count == 0) return;

        _net.SendAll(new StateDigest(profile, hash, count), unreliable: false);
    }

    private void OnDigestReceived(StateDigest digest)
    {
        if (_masterSwitch.IsMaster) return;

        var (profile, localHash, localCount) = ComputeLocalDigest();
        if (!string.Equals(profile, digest.ProfileName, StringComparison.Ordinal)) return;

        var now = _options.TimeProvider.GetUtcNow();

        if (localCount == digest.Count && localHash == digest.Hash)
        {
            lock (_stateLock)
            {
                _isInSync = true;
                _lastSyncedUtc = now;
            }
            PublishSyncStatus();
            return;
        }

        // Wait if local edits or verifications are currently in flight
        var quiet = IsQuietForReconcile(now);
        lock (_stateLock) _isInSync = false;
        PublishSyncStatus();

        if (!quiet) return;

        Log.Debug("[StateSync] State digest mismatch for {Profile} (local={LocalHash:X16}/{LocalCount}, master={MasterHash:X16}/{MasterCount}); requesting resync",
            profile, localHash, localCount, digest.Hash, digest.Count);
        RequestFullSync(force: false);
    }

    private (string Profile, ulong Hash, int Count) ComputeLocalDigest()
    {
        List<(string Name, object Value, double Epsilon)> entries = [];
        string profile;

        lock (_stateLock)
        {
            profile = _currentProfileName;
            foreach (var link in _statefulByName.Values)
            {
                if (link.TryGetCurrentValue(out var value))
                    entries.Add((link.Get, value, link.Epsilon));
            }
        }

        return (profile, StateValueComparer.ComputeDigest(entries), entries.Count);
    }

    private bool IsQuietForReconcile(DateTimeOffset now)
    {
        lock (_stateLock)
        {
            foreach (var link in _statefulByName.Values)
            {
                if (link.HasPendingTarget) return false;
                if (now - link.LastLocalChangeUtc < _options.ReconcileQuietWindow) return false;
            }
        }

        return true;
    }

    private void PublishSyncStatus()
    {
        SyncStatus status;
        lock (_stateLock)
        {
            var pending = 0;
            foreach (var link in _statefulByName.Values)
            {
                if (link.HasPendingTarget) pending++;
            }

            status = new(
                _currentProfileName,
                _statefulByName.Count,
                pending,
                _failedConvergences,
                _isInSync && pending == 0,
                _lastSyncedUtc);
        }

        _syncStatus.OnNext(status);
    }

    private void AddLink<TPacket>(RefAction<TPacket> modify)
        where TPacket : unmanaged
    {
        _d.Add(_sim.Stream<TPacket>()
            .Sample(_options.PhysicsSampleInterval, new EventLoopScheduler()) // 20 fps
            .Where(_ => _masterSwitch.IsMaster)
            .Subscribe(update =>
            {
                modify(ref update);
                try { _net.SendAll(update, true); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Error while sending packet {Packet}", typeof(TPacket).Name); }
            }, ex => { Log.Fatal(ex, "[Coordinator] Error while processing a message from sim"); }));

        _d.Add(_net.Stream<TPacket>()
            .Where(_ => !_masterSwitch.IsMaster)
            .Subscribe(update =>
            {
                try { _sim.Set(update); }
                catch (Exception e) { Log.Error(e, "[Coordinator] Error processing packet {Packet}", typeof(TPacket).Name); }
            }, ex => { Log.Fatal(ex, "[Coordinator] Error while processing a message from client"); }));
    }

    private void AttachLink(VariableLink link)
    {
        var master = link.IsMasterOnly;
        var getVar = link.Get;

        var simRx = _sim.Stream(getVar, link.Units);
        if (master && _options.MasterVarSampleInterval > TimeSpan.Zero)
            simRx = simRx.Sample(_options.MasterVarSampleInterval, _options.Scheduler); // 33 fps

        // Always observe local state readback regardless of master/slave role so
        // pre-apply state checks, snapshots, and closed-loop verification always have fresh values.
        simRx = simRx.Do(value => OnLocalSimEmission(link, value));

        simRx = simRx.Where(_ => !master || _masterSwitch.IsMaster);

        if (getVar.Length > 0 && getVar[0] == 'H' && _options.HEventDelay > TimeSpan.Zero)
            simRx = simRx.Delay(_options.HEventDelay, _options.Scheduler);

        _cSubs.Add(simRx.Subscribe(value =>
        {
            if (!master)
            {
                // Suppress echoes of remote-applied writes or active stepped convergence progress
                if (link.ConsumeSuppressFlag()) return;
                if (_echoSuppressor.ShouldSuppress(getVar, value)) return;

                // Genuine local change: arm cross-variable skips
                foreach (var def in link.Definitions)
                {
                    if (!string.IsNullOrWhiteSpace(def.Skip))
                        _echoSuppressor.ExpectAny(def.Skip, _options.EchoSuppressTtl);
                }
            }

            _net.SendAll(new Update(getVar, value), unreliable: master);
            Log.Verbose("[PACKET] SENT {Name} {Value}", getVar, value);
        }));

        _cSubs.Add(_net.Stream<Update>()
            .Where(update => update.Name == getVar)
            .Do(update => Log.Verbose("[PACKET] RECV {Name} {Value}", getVar, update.Value))
            .Where(_ => !master || !_masterSwitch.IsMaster)
            .Subscribe(update => ApplyRemoteUpdate(link, update.Value, fromSnapshot: false)));
    }

    private void OnLocalSimEmission(VariableLink link, object value)
    {
        var now = _options.TimeProvider.GetUtcNow();
        var pendingCleared = false;
        var suppressedByConvergence = false;

        lock (link.Gate)
        {
            var hadPrev = link.HasCurrentValue;
            var prev = link.CurrentValue;

            link.CurrentValue = value;
            link.HasCurrentValue = true;
            link.LastLocalChangeUtc = now;

            if (link.PendingTarget is { } pending)
            {
                if (StateValueComparer.AreEqual(value, pending.TargetValue, link.Epsilon))
                {
                    // Reached remote target -> converge cleanly & suppress rebroadcast
                    link.ClearPendingTargetLocked();
                    pendingCleared = true;
                    suppressedByConvergence = true;
                }
                else if (!hadPrev || IsMovingTowardTarget(prev, value, pending.TargetValue))
                {
                    // Initial readback learned while converging, or intermediate step toward target
                    // (e.g. multi-detent rotary knob INC/DEC). Keep converging & do not echo back.
                    suppressedByConvergence = true;
                }
                else
                {
                    // Genuine local pilot override away from remote target -> cancel pending remote target
                    link.ClearPendingTargetLocked();
                    pendingCleared = true;
                }
            }

            if (suppressedByConvergence && !link.IsMasterOnly)
                link.SetSuppressNextEmissionLocked();
        }

        if (pendingCleared)
        {
            // Clear any remaining expected value echo entry so subsequent pilot input isn't eaten
            _echoSuppressor.Clear(link.Get);
            PublishSyncStatus();
        }
    }

    private static bool IsMovingTowardTarget(object? prev, object current, object target)
    {
        if (!StateValueComparer.TryToDouble(prev, out var dp) ||
            !StateValueComparer.TryToDouble(current, out var dc) ||
            !StateValueComparer.TryToDouble(target, out var dt))
        {
            return false;
        }

        var prevDist = Math.Abs(dt - dp);
        var currDist = Math.Abs(dt - dc);
        return currDist < prevDist;
    }

    /// <summary>
    /// Applies a remote value to a variable link with pre-apply state checking,
    /// value-aware echo suppression, and optional closed-loop verification.
    /// Returns true if a simulator write was executed; false if skipped as already equal.
    /// </summary>
    private bool ApplyRemoteUpdate(VariableLink link, object remoteValue, bool fromSnapshot)
    {
        if (link.IsMasterOnly && _masterSwitch.IsMaster) return false;

        object? currentSnapshot;
        bool hasCurrent;
        long generation;

        lock (link.Gate)
        {
            hasCurrent = link.HasCurrentValue;
            currentSnapshot = link.CurrentValue;

            // 1. Pre-apply state check: if local state already equals target, skip write & do not arm echo suppressor
            if (link.IsStateful && hasCurrent && StateValueComparer.AreEqual(currentSnapshot, remoteValue, link.Epsilon))
            {
                if (link.PendingTarget is not null)
                {
                    link.ClearPendingTargetLocked();
                    _echoSuppressor.Clear(link.Get);
                }
                Log.Verbose("[StateSync] SKIP_EQUAL {Name} local={Local} target={Target}", link.Get, currentSnapshot, remoteValue);
                return false;
            }

            generation = ++link.TargetGeneration;
            link.ClearPendingTargetLocked();
        }

        // 2. Plan simulator actions first so pure no-op expressions (e.g. PMDG momentary button release
        //    evaluating to bare "(>K:ROTOR_BRAKE)") never arm echo suppression or verification retries!
        var actions = BuildLinkActions(link, remoteValue, currentSnapshot ?? remoteValue);
        if (actions.Count == 0)
            return false;

        // 3. Arm value-aware echo suppression (for shared bidirectional vars)
        ArmEchoSuppression(link, remoteValue);

        // 4. Register PendingTarget BEFORE executing so synchronous/fast intermediate readbacks
        //    during DispatchActions recognize they are part of active convergence.
        var shouldVerify = link.Verify && link.MaxRetries > 0;
        SingleAssignmentDisposable? verifyTimer = null;
        if (shouldVerify)
        {
            verifyTimer = new();
            lock (link.Gate)
            {
                if (link.TargetGeneration == generation)
                    link.PendingTarget = new(remoteValue, generation, link.MaxRetries, verifyTimer);
            }
        }

        // 5. Execute planned writes against simulator
        DispatchActions(actions);

        // 6. Arm verification timer if target hasn't already converged synchronously during execution
        if (shouldVerify && verifyTimer is not null)
        {
            bool stillPending;
            lock (link.Gate)
                stillPending = link.TargetGeneration == generation && link.PendingTarget is not null;

            if (stillPending)
            {
                verifyTimer.Disposable = _options.Scheduler.Schedule(
                    TimeSpan.FromMilliseconds(link.VerifyMs),
                    () => OnVerifyTick(link, remoteValue, generation, link.MaxRetries));
            }

            PublishSyncStatus();
        }
        else if (!fromSnapshot)
        {
            PublishSyncStatus();
        }

        return true;
    }

    private void ArmEchoSuppression(VariableLink link, object remoteValue)
    {
        if (link.IsMasterOnly) return;

        if (link.IsStateful)
            _echoSuppressor.ExpectValue(link.Get, remoteValue, link.Epsilon, _options.EchoSuppressTtl);
        else
            _echoSuppressor.ExpectAny(link.Get, _options.EchoSuppressTtl);
    }

    private readonly record struct PlannedAction(bool IsSet, string TargetOrExpr, string? Units, object[]? Values);

    private static List<PlannedAction> BuildLinkActions(VariableLink link, object targetValue, object currentValue)
    {
        var actions = new List<PlannedAction>(link.Definitions.Length);

        foreach (var def in link.Definitions)
        {
            if (link.IsMasterOnly)
            {
                var set = def.ParseSet(targetValue, currentValue, out var units, out var values);
                if (values.Length == 0) continue;
                actions.Add(new(true, set, units, values));
            }
            else if (def.UsesDirectLVarWrite)
            {
                // Route plain shared LVar writes via SimConnect SetDataOnSimObject instead of
                // the single-slot FSC_EXE ClientData buffer so burst snapshots (e.g. Fenix 800+ vars)
                // apply atomically without overwriting one another.
                actions.Add(new(true, link.Get, link.Units, [targetValue]));
            }
            else
            {
                var expression = def.Set(targetValue, currentValue);
                if (IsNoOpExpression(expression)) continue;

                if (expression.Contains(">K:#", StringComparison.Ordinal))
                {
                    var set = def.ParseSet(targetValue, currentValue, out var units, out var values);
                    if (values.Length == 0) continue;
                    actions.Add(new(true, set, units, values));
                }
                else
                {
                    actions.Add(new(false, expression, null, null));
                }
            }
        }

        return actions;
    }

    private void DispatchActions(List<PlannedAction> actions)
    {
        foreach (var a in actions)
        {
            if (a.IsSet)
                _sim.Set(a.TargetOrExpr, a.Units, a.Values!);
            else
                _sim.Execute(a.TargetOrExpr);
        }
    }

    internal static bool IsNoOpExpression(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return true;

        var trimmed = expression.Trim();
        // Catch JS template no-ops like "`${(value == 100) ? 32801 : ''} (>K:ROTOR_BRAKE)`" -> "(>K:ROTOR_BRAKE)"
        if (trimmed.Equals("(>K:ROTOR_BRAKE)", StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private bool ExecuteLinkDefinitions(VariableLink link, object targetValue, object currentValue)
    {
        var actions = BuildLinkActions(link, targetValue, currentValue);
        if (actions.Count == 0) return false;
        DispatchActions(actions);
        return true;
    }

    private void OnVerifyTick(VariableLink link, object targetValue, long generation, int retriesRemaining)
    {
        object? current;
        bool hasCurrent;

        lock (link.Gate)
        {
            if (link.TargetGeneration != generation || link.PendingTarget is null)
                return;

            hasCurrent = link.HasCurrentValue;
            current = link.CurrentValue;

            if (hasCurrent && StateValueComparer.AreEqual(current, targetValue, link.Epsilon))
            {
                link.ClearPendingTargetLocked();
                _echoSuppressor.Clear(link.Get);
                PublishSyncStatus();
                return;
            }

            if (retriesRemaining <= 0)
            {
                link.ClearPendingTargetLocked();
                Interlocked.Increment(ref _failedConvergences);
                Log.Warning("[StateSync] Variable {Name} failed to converge: local={Local}, target={Target}",
                    link.Get, current, targetValue);
                PublishSyncStatus();
                return;
            }
        }

        // Still not at target -> re-arm suppression, re-register target timer, and re-apply using latest readback as `current`
        Log.Debug("[StateSync] Retry {Name}: local={Local}, target={Target} (remaining={Remaining})",
            link.Get, current, targetValue, retriesRemaining);

        ArmEchoSuppression(link, targetValue);

        var nextRetries = retriesRemaining - 1;
        var nextTimer = new SingleAssignmentDisposable();
        lock (link.Gate)
        {
            if (link.TargetGeneration != generation)
                return;

            link.PendingTarget = new(targetValue, generation, nextRetries, nextTimer);
        }

        ExecuteLinkDefinitions(link, targetValue, current ?? targetValue);

        bool stillPending;
        lock (link.Gate)
            stillPending = link.TargetGeneration == generation && link.PendingTarget is not null;

        if (stillPending)
        {
            nextTimer.Disposable = _options.Scheduler.Schedule(
                TimeSpan.FromMilliseconds(link.VerifyMs),
                () => OnVerifyTick(link, targetValue, generation, nextRetries));
        }
    }

    private sealed class VariableLink
    {
        public readonly Lock Gate = new();
        public string Get { get; }
        public string Units { get; }
        public bool IsMasterOnly { get; }
        public bool IsStateful { get; }
        public double Epsilon { get; }
        public bool Verify { get; }
        public int MaxRetries { get; }
        public int VerifyMs { get; }
        public Definition[] Definitions { get; }

        public object? CurrentValue;
        public bool HasCurrentValue;
        public DateTimeOffset LastLocalChangeUtc = DateTimeOffset.MinValue;
        public long TargetGeneration;
        public PendingTargetState? PendingTarget;

        private int _suppressFlags;

        public bool HasPendingTarget
        {
            get
            {
                lock (Gate) return PendingTarget is not null;
            }
        }

        public VariableLink(string get, bool shared, Definition[] definitions)
        {
            Get = get;
            IsMasterOnly = !shared;
            Definitions = definitions;
            Units = definitions[0].Units;
            IsStateful = definitions[0].IsStateful;
            Epsilon = definitions.Min(d => d.Epsilon);
            Verify = IsStateful && definitions.Any(d => d.Verify);
            MaxRetries = Verify ? definitions.Max(d => d.MaxRetries) : 0;
            VerifyMs = definitions.Max(d => d.VerifyMs);
        }

        public bool TryGetCurrentValue(out object value)
        {
            lock (Gate)
            {
                if (HasCurrentValue && CurrentValue is not null)
                {
                    value = CurrentValue;
                    return true;
                }
            }

            value = null!;
            return false;
        }

        public void SetSuppressNextEmissionLocked() => _suppressFlags++;

        public bool ConsumeSuppressFlag()
        {
            lock (Gate)
            {
                if (_suppressFlags <= 0) return false;
                _suppressFlags--;
                return true;
            }
        }

        public void ClearPendingTargetLocked()
        {
            PendingTarget?.Timer.Dispose();
            PendingTarget = null;
        }

        public void CancelVerification()
        {
            lock (Gate)
            {
                TargetGeneration++;
                ClearPendingTargetLocked();
            }
        }
    }

    private sealed record PendingTargetState(
        object TargetValue,
        long Generation,
        int RetriesRemaining,
        IDisposable Timer);

    internal record Update(string Name, object Value)
    {
        public class Codec : IPacketCodec<Update>
        {
            public void Encode(Update packet, BinaryWriter bw)
            {
                bw.Write(packet.Name);
                StateValueComparer.WriteValue(bw, packet.Value);
            }

            public Update Decode(BinaryReader br)
            {
                var name = br.ReadString();
                var value = StateValueComparer.ReadValue(br);
                return new(name, value);
            }
        }
    }

    internal record StateEntry(string Name, object Value);

    internal record StateSnapshotRequest(string ProfileName)
    {
        public class Codec : IPacketCodec<StateSnapshotRequest>
        {
            public void Encode(StateSnapshotRequest packet, BinaryWriter bw) => bw.Write(packet.ProfileName);
            public StateSnapshotRequest Decode(BinaryReader br) => new(br.ReadString());
        }
    }

    internal record StateSnapshot(string ProfileName, StateEntry[] Entries, int ChunkIndex, int ChunkCount)
    {
        public class Codec : IPacketCodec<StateSnapshot>
        {
            public void Encode(StateSnapshot packet, BinaryWriter bw)
            {
                bw.Write(packet.ProfileName);
                bw.Write(packet.ChunkIndex);
                bw.Write(packet.ChunkCount);
                bw.Write(packet.Entries.Length);
                foreach (var entry in packet.Entries)
                {
                    bw.Write(entry.Name);
                    StateValueComparer.WriteValue(bw, entry.Value);
                }
            }

            public StateSnapshot Decode(BinaryReader br)
            {
                var profile = br.ReadString();
                var chunkIndex = br.ReadInt32();
                var chunkCount = br.ReadInt32();
                var count = br.ReadInt32();
                var entries = new StateEntry[count];
                for (var i = 0; i < count; i++)
                {
                    var name = br.ReadString();
                    var value = StateValueComparer.ReadValue(br);
                    entries[i] = new(name, value);
                }

                return new(profile, entries, chunkIndex, chunkCount);
            }
        }
    }

    internal record StateDigest(string ProfileName, ulong Hash, int Count)
    {
        public class Codec : IPacketCodec<StateDigest>
        {
            public void Encode(StateDigest packet, BinaryWriter bw)
            {
                bw.Write(packet.ProfileName);
                bw.Write(packet.Hash);
                bw.Write(packet.Count);
            }

            public StateDigest Decode(BinaryReader br) =>
                new(br.ReadString(), br.ReadUInt64(), br.ReadInt32());
        }
    }

    internal class InteractCodec : IPacketCodec<Interact>
    {
        public void Encode(Interact packet, BinaryWriter bw)
        {
            bw.Write(packet.Instrument);
            bw.Write(packet.Event);
            bw.Write(packet.Id);
            WriteNullableString(bw, packet.Value);
            WriteNullableString(bw, packet.Context);
            WriteNullableString(bw, packet.ExpectedState);
        }

        public Interact Decode(BinaryReader br)
        {
            var instrument = br.ReadString();
            var @event = br.ReadString();
            var id = br.ReadString();
            var value = ReadNullableString(br);
            var context = ReadNullableString(br);
            var expectedState = ReadNullableString(br);
            return new(instrument, @event, id, value, context, expectedState);
        }

        private static void WriteNullableString(BinaryWriter bw, string? value)
        {
            bw.Write(value is not null);
            if (value is not null) bw.Write(value);
        }

        private static string? ReadNullableString(BinaryReader br) =>
            br.ReadBoolean() ? br.ReadString() : null;
    }

    delegate void RefAction<T>(ref T value);
}
