namespace FsCopilot.Simulation.Gsx;

using Connection;
using Network;

/// <summary>
/// Synchronizes FSDreamTeam GSX Pro actions and safe control states from Host (Master) to Slave
/// only when both peers report Couatl running (L:FSDT_GSX_COUATL_STARTED == 1).
/// </summary>
public sealed class GsxSyncService : IDisposable
{
    private readonly ISimClient _sim;
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly GsxSyncOptions _options;
    private readonly string _localPeerId;
    private readonly CompositeDisposable _d = new();
    private readonly BehaviorSubject<GsxStatus> _status = new(GsxStatus.Initial);
    private readonly Lock _gate = new();

    private readonly Dictionary<string, PeerGsxInfo> _remotePeers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _connectedPeerIds = new(StringComparer.Ordinal);
    private readonly Dictionary<GsxService, GsxServiceState> _localServiceStates = new();
    private readonly Dictionary<string, double> _localControlVars = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _savedGuardValues = new(StringComparer.Ordinal);
    private readonly Dictionary<GsxService, DateTimeOffset> _lastReconcileTriggerUtc = new();
    private readonly Queue<Action> _slaveCommandQueue = new();

    private bool _localCouatlStarted;
    private bool _localMenuOpen;
    private int _localJetway;
    private int _localStairs;
    private bool _localGpuConnected;
    private bool _localFuelHoseConnected;
    private int _localPushbackStatus;
    private GsxStateSnapshotPacket? _lastMasterStateSnapshot;
    private int _localMajor;
    private int _localMinor;
    private int _localBuild;
    private bool _slaveGuardsApplied;
    private bool _slaveQueueRunning;
    private bool _versionMismatchAccepted;
    private string? _acceptedVersionPair;
    private string? _lastAction;
    private DateTimeOffset _lastMasterMenuChoiceUtc = DateTimeOffset.MinValue;
    private readonly SerialDisposable _queueTimer = new();
    private readonly Subject<Unit> _localCapabilitiesDirty = new();
    private readonly Subject<Unit> _stateSnapshotDirty = new();

    public IObservable<GsxStatus> Status => _status.AsObservable();
    public GsxStatus CurrentStatus => _status.Value;

    public GsxSyncService(ISimClient sim, INetwork net, MasterSwitch masterSwitch)
        : this(sim, net, masterSwitch, Guid.NewGuid().ToString("N")[..8], GsxSyncOptions.Default)
    {
    }

    public GsxSyncService(
        ISimClient sim,
        INetwork net,
        MasterSwitch masterSwitch,
        string localPeerId,
        GsxSyncOptions options)
    {
        _sim = sim;
        _net = net;
        _masterSwitch = masterSwitch;
        _localPeerId = localPeerId;
        _options = options;

        _net.RegisterPacket<GsxCapabilities, GsxCapabilities.Codec>();
        _net.RegisterPacket<GsxServiceCommand, GsxServiceCommand.Codec>();
        _net.RegisterPacket<GsxMenuChoicePacket, GsxMenuChoicePacket.Codec>();
        _net.RegisterPacket<GsxControlVarPacket, GsxControlVarPacket.Codec>();
        _net.RegisterPacket<GsxStateSnapshotPacket, GsxStateSnapshotPacket.Codec>();

        _d.Add(_queueTimer);

        var capStream = _options.CapabilitiesDebounce > TimeSpan.Zero
            ? _localCapabilitiesDirty.Throttle(_options.CapabilitiesDebounce, _options.Scheduler)
            : _localCapabilitiesDirty.AsObservable();

        _d.Add(capStream.Subscribe(_ =>
        {
            BroadcastCapabilities();
            UpdateActivationAndGuards();
        }));

        var snapStream = _options.StateSnapshotDebounce > TimeSpan.Zero
            ? _stateSnapshotDirty.Throttle(_options.StateSnapshotDebounce, _options.Scheduler)
            : _stateSnapshotDirty.AsObservable();

        _d.Add(snapStream.Subscribe(_ =>
        {
            if (IsHostSyncActive()) BroadcastStateSnapshot();
            PublishStatus();
        }));

        if (_options.StateReconcileInterval > TimeSpan.Zero)
        {
            _d.Add(Observable.Interval(_options.StateReconcileInterval, _options.Scheduler)
                .Subscribe(_ =>
                {
                    if (IsHostSyncActive()) BroadcastStateSnapshot();
                }));
        }

        // 1. Watch local GSX presence & version
        WatchLocalDouble(GsxVars.CouatlStarted, v =>
        {
            var started = v >= 0.5;
            bool changed;
            lock (_gate)
            {
                changed = _localCouatlStarted != started;
                _localCouatlStarted = started;
            }

            if (changed)
            {
                Log.Debug("[GSX] Local Couatl status changed: {Started}", started);
                _localCapabilitiesDirty.OnNext(Unit.Default);
            }
        });

        WatchLocalDouble(GsxVars.VersionMajor, v => UpdateLocalVersion(major: (int)Math.Round(v)));
        WatchLocalDouble(GsxVars.VersionMinor, v => UpdateLocalVersion(minor: (int)Math.Round(v)));
        WatchLocalDouble(GsxVars.VersionBuild, v => UpdateLocalVersion(build: (int)Math.Round(v)));

        // 2. Capture initial values of Slave conflict-guard LVars so we can restore them cleanly
        foreach (var guardVar in GsxVars.SlaveConflictGuardVars)
        {
            var captured = guardVar;
            WatchLocalDouble(captured, v =>
            {
                lock (_gate)
                {
                    if (!_slaveGuardsApplied)
                        _savedGuardValues[captured] = v;
                }
            });
        }

        // 3. Watch GSX service state telemetry (Host emits transitions & snapshots; Slave reconciles state)
        foreach (var svc in GsxVars.Services)
        {
            var def = svc;
            WatchLocalDouble(def.StateLVar, v => OnLocalServiceStateChanged(def, (GsxServiceState)(int)Math.Round(v)));
        }

        // 3b. Watch GSX ground equipment & pushback status telemetry for state verification/reconciliation
        WatchLocalDouble(GsxVars.JetwayState, v => OnLocalEquipmentChanged(jetway: (int)Math.Round(v)));
        WatchLocalDouble(GsxVars.StairsState, v => OnLocalEquipmentChanged(stairs: (int)Math.Round(v)));
        WatchLocalDouble(GsxVars.GpuConnected, v => OnLocalEquipmentChanged(gpuConnected: v >= 0.5));
        WatchLocalDouble(GsxVars.FuelHoseConnected, v => OnLocalEquipmentChanged(fuelHoseConnected: v >= 0.5));
        WatchLocalDouble(GsxVars.PushbackStatus, v => OnLocalEquipmentChanged(pushbackStatus: (int)Math.Round(v)));

        // 4. Watch GSX menu open state & menu choice (0..9; -1 is Couatl reset)
        WatchLocalDouble(GsxVars.MenuOpen, v => { lock (_gate) _localMenuOpen = v >= 0.5; });
        WatchLocalDouble(GsxVars.MenuChoice, OnLocalMenuChoice);

        // 5. Watch safe writable Category B GSX control LVars
        foreach (var ctrlVar in GsxVars.SafeControlVars)
        {
            var captured = ctrlVar;
            WatchLocalDouble(captured, v => OnLocalControlVarChanged(captured, v));
        }

        // 6. Track peers & Master/Slave role changes
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => UpdateActivationAndGuards()));

        // 7. Subscribe to incoming GSX network packets
        _d.Add(_net.Stream<GsxCapabilities>().Subscribe(OnRemoteCapabilities));
        _d.Add(_net.Stream<GsxServiceCommand>().Subscribe(OnRemoteServiceCommand));
        _d.Add(_net.Stream<GsxMenuChoicePacket>().Subscribe(OnRemoteMenuChoice));
        _d.Add(_net.Stream<GsxControlVarPacket>().Subscribe(OnRemoteControlVar));
        _d.Add(_net.Stream<GsxStateSnapshotPacket>().Subscribe(OnRemoteStateSnapshot));
    }

    public void Dispose()
    {
        RestoreSlaveGuards();
        _d.Dispose();
        _localCapabilitiesDirty.OnCompleted();
        _localCapabilitiesDirty.Dispose();
        _stateSnapshotDirty.OnCompleted();
        _stateSnapshotDirty.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    /// <summary>
    /// Manually accepts a detected GSX version mismatch and activates GSX sync for the current version pair.
    /// </summary>
    public void AcceptVersionMismatch()
    {
        bool becameActive;
        lock (_gate)
        {
            var wasActive = ComputeIsActiveLocked();
            if (HasVersionMismatchLocked(out var pair))
            {
                _versionMismatchAccepted = true;
                _acceptedVersionPair = pair;
                _lastAction = "Accepted GSX version mismatch";
            }
            becameActive = !wasActive && ComputeIsActiveLocked();
        }

        Log.Warning("[GSX] User accepted GSX version mismatch ({Pair}); enabling GSX sync", _acceptedVersionPair);
        UpdateActivationAndGuards();

        if (becameActive && _masterSwitch.IsMaster)
        {
            SendControlVarsSnapshot();
            BroadcastStateSnapshot();
        }
    }

    /// <summary>
    /// Revokes acceptance of a GSX version mismatch and keeps GSX sync disabled until versions match.
    /// </summary>
    public void DeclineVersionMismatch()
    {
        lock (_gate)
        {
            _versionMismatchAccepted = false;
            _acceptedVersionPair = null;
            _lastAction = "GSX sync disabled due to version mismatch";
        }

        UpdateActivationAndGuards();
    }

    /// <summary>
    /// Re-broadcasts local GSX version/capabilities and requests peers to reply with theirs.
    /// </summary>
    public void RecheckVersion()
    {
        BroadcastCapabilities(requestReply: true);
        PublishStatus();
    }

    /// <summary>
    /// Allows external hooks (e.g. a future JS GSX toolbar hook) to forward a label-verified
    /// menu selection from Host to Slave.
    /// </summary>
    public void SendMenuChoice(int choice, string? menuTitle = null, string? itemLabel = null)
    {
        if (!IsHostSyncActive()) return;
        if (choice is < 0 or > 9) return;

        lock (_gate)
        {
            _lastMasterMenuChoiceUtc = _options.TimeProvider.GetUtcNow();
            _lastAction = string.IsNullOrWhiteSpace(itemLabel)
                ? $"Sent GSX menu choice #{choice + 1}"
                : $"Sent GSX menu: {itemLabel}";
        }

        _net.SendAll(new GsxMenuChoicePacket(choice, menuTitle ?? string.Empty, itemLabel ?? string.Empty), unreliable: false);
        PublishStatus();
    }

    private void WatchLocalDouble(string lvar, Action<double> onValue)
    {
        _d.Add(_sim.Stream(lvar, "Number").Subscribe(raw =>
        {
            if (StateValueComparer.TryToDouble(raw, out var d))
                onValue(d);
        }));
    }

    private void UpdateLocalVersion(int? major = null, int? minor = null, int? build = null)
    {
        var changed = false;
        lock (_gate)
        {
            if (major.HasValue && _localMajor != major.Value) { _localMajor = major.Value; changed = true; }
            if (minor.HasValue && _localMinor != minor.Value) { _localMinor = minor.Value; changed = true; }
            if (build.HasValue && _localBuild != build.Value) { _localBuild = build.Value; changed = true; }
        }

        if (changed)
            _localCapabilitiesDirty.OnNext(Unit.Default);
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        var hasNewPeer = false;
        lock (_gate)
        {
            var currentIds = peers.Select(p => p.PeerId).ToHashSet(StringComparer.Ordinal);
            foreach (var id in currentIds)
            {
                if (_connectedPeerIds.Add(id)) hasNewPeer = true;
            }

            foreach (var removed in _connectedPeerIds.Where(id => !currentIds.Contains(id)).ToArray())
            {
                _connectedPeerIds.Remove(removed);
                _remotePeers.Remove(removed);
            }

            if (_connectedPeerIds.Count == 0)
            {
                _versionMismatchAccepted = false;
                _acceptedVersionPair = null;
            }
        }

        if (hasNewPeer)
            BroadcastCapabilities(requestReply: true);

        UpdateActivationAndGuards();
    }

    private void BroadcastCapabilities(bool requestReply = false)
    {
        GsxCapabilities packet;
        bool hasPeers;
        lock (_gate)
        {
            hasPeers = _connectedPeerIds.Count > 0;
            packet = new(_localPeerId, _localCouatlStarted, _localMajor, _localMinor, _localBuild, requestReply);
        }

        if (!hasPeers) return;
        _net.SendAll(packet, unreliable: false);
    }

    private void OnRemoteCapabilities(GsxCapabilities cap)
    {
        if (string.Equals(cap.PeerId, _localPeerId, StringComparison.Ordinal)) return;

        bool becameActive;
        lock (_gate)
        {
            var wasActive = ComputeIsActiveLocked();
            _remotePeers[cap.PeerId] = new(cap.HasGsx, cap.Major, cap.Minor, cap.Build);

            // Reset acceptance if version pair changed
            if (HasVersionMismatchLocked(out var pair) &&
                !string.Equals(_acceptedVersionPair, pair, StringComparison.Ordinal))
            {
                _versionMismatchAccepted = false;
                _acceptedVersionPair = null;
            }

            becameActive = !wasActive && ComputeIsActiveLocked();
        }

        Log.Information("[GSX] Peer {PeerId} capabilities: HasGsx={HasGsx}, Version={Major}.{Minor}.{Build}",
            cap.PeerId, cap.HasGsx, cap.Major, cap.Minor, cap.Build);

        if (cap.RequestReply)
            BroadcastCapabilities(requestReply: false);

        UpdateActivationAndGuards();

        // When GSX sync becomes active, Master pushes current safe control vars & full GSX state snapshot
        if (becameActive && _masterSwitch.IsMaster)
        {
            SendControlVarsSnapshot();
            BroadcastStateSnapshot();
        }
    }

    private void OnLocalEquipmentChanged(
        int? jetway = null,
        int? stairs = null,
        bool? gpuConnected = null,
        bool? fuelHoseConnected = null,
        int? pushbackStatus = null)
    {
        var changed = false;
        lock (_gate)
        {
            if (jetway.HasValue && _localJetway != jetway.Value) { _localJetway = jetway.Value; changed = true; }
            if (stairs.HasValue && _localStairs != stairs.Value) { _localStairs = stairs.Value; changed = true; }
            if (gpuConnected.HasValue && _localGpuConnected != gpuConnected.Value) { _localGpuConnected = gpuConnected.Value; changed = true; }
            if (fuelHoseConnected.HasValue && _localFuelHoseConnected != fuelHoseConnected.Value) { _localFuelHoseConnected = fuelHoseConnected.Value; changed = true; }
            if (pushbackStatus.HasValue && _localPushbackStatus != pushbackStatus.Value) { _localPushbackStatus = pushbackStatus.Value; changed = true; }
        }

        if (changed)
            _stateSnapshotDirty.OnNext(Unit.Default);
    }

    private void OnLocalServiceStateChanged(GsxServiceDefinition def, GsxServiceState newState)
    {
        GsxServiceState prevState;
        bool shouldEmit;
        bool stateChanged;

        lock (_gate)
        {
            var hadPrev = _localServiceStates.TryGetValue(def.Service, out prevState);
            stateChanged = !hadPrev || prevState != newState;
            _localServiceStates[def.Service] = newState;

            var withinMenuWindow = _options.TimeProvider.GetUtcNow() - _lastMasterMenuChoiceUtc
                                   <= _options.MenuToServiceCorrelationWindow;

            // Emit when Master initiates a service (genuine state transition into Requested or Performing)
            // OR disconnects toggleable ground equipment (Jetways / Stairs / GPU: Performing/Completed -> Callable)
            // without a menu choice having already just forwarded the exact same user click.
            var startedTransition = hadPrev && (
                (newState == GsxServiceState.Requested && prevState != GsxServiceState.Requested && prevState != GsxServiceState.Performing) ||
                (newState == GsxServiceState.Performing && prevState is GsxServiceState.Callable or GsxServiceState.Completed));

            var disconnectedToggleTransition = hadPrev && def.IsToggleEquipment &&
                newState == GsxServiceState.Callable &&
                prevState is GsxServiceState.Performing or GsxServiceState.Completed;

            shouldEmit = _masterSwitch.IsMaster
                         && ComputeIsActiveLocked()
                         && (startedTransition || disconnectedToggleTransition)
                         && !withinMenuWindow;
        }

        if (stateChanged)
            _stateSnapshotDirty.OnNext(Unit.Default);

        if (!shouldEmit) return;

        Log.Debug("[GSX] Host service transition {Service}: {Prev} -> {New}", def.Service, prevState, newState);
        lock (_gate) _lastAction = newState == GsxServiceState.Callable
            ? $"Host disconnected GSX {def.Service}"
            : $"Host started GSX {def.Service}";
        _net.SendAll(new GsxServiceCommand(def.Service, newState), unreliable: false);
        PublishStatus();
    }

    private void OnLocalMenuChoice(double rawChoice)
    {
        var choice = (int)Math.Round(rawChoice);
        if (choice is < 0 or > 9) return;
        if (!IsHostSyncActive()) return;

        SendMenuChoice(choice);
    }

    private void OnLocalControlVarChanged(string name, double value)
    {
        bool shouldEmit;
        lock (_gate)
        {
            if (_localControlVars.TryGetValue(name, out var prev) &&
                StateValueComparer.AreEqual(prev, value, StateValueComparer.DefaultEpsilon))
            {
                return;
            }

            _localControlVars[name] = value;
            shouldEmit = _masterSwitch.IsMaster && ComputeIsActiveLocked();
        }

        if (!shouldEmit) return;
        _net.SendAll(new GsxControlVarPacket(name, value), unreliable: false);
    }

    private void SendControlVarsSnapshot()
    {
        KeyValuePair<string, double>[] snapshot;
        lock (_gate) snapshot = _localControlVars.ToArray();

        foreach (var (name, value) in snapshot)
            _net.SendAll(new GsxControlVarPacket(name, value), unreliable: false);
    }

    private void OnRemoteServiceCommand(GsxServiceCommand cmd)
    {
        if (!IsSlaveSyncActive()) return;
        if (!GsxVars.ServiceById.TryGetValue(cmd.Service, out var def)) return;

        if (def.IsPushback && !_options.AllowSlavePushback)
        {
            Log.Information("[GSX] Skipping Slave pushback trigger (AllowSlavePushback=false; Master physics drives pushback)");
            lock (_gate) _lastAction = "Pushback driven by Master physics";
            PublishStatus();
            return;
        }

        // State-check-before-trigger:
        //   - For start/request: skip if Slave is already Requested or Performing this service.
        //   - For toggle disconnect (TargetState == Callable): only trigger if Slave is currently connected/active!
        lock (_gate)
        {
            _localServiceStates.TryGetValue(cmd.Service, out var localState);
            if (cmd.TargetState == GsxServiceState.Callable && def.IsToggleEquipment)
            {
                var slaveConnected = IsLocalEquipmentConnectedLocked(def, localState);
                if (!slaveConnected)
                {
                    Log.Debug("[GSX] Slave {Service} already disconnected; skipping toggle", cmd.Service);
                    return;
                }
            }
            else if (localState is GsxServiceState.Requested or GsxServiceState.Performing)
            {
                Log.Debug("[GSX] Slave already in state {State} for {Service}; skipping trigger", localState, cmd.Service);
                return;
            }

            _lastReconcileTriggerUtc[cmd.Service] = _options.TimeProvider.GetUtcNow();
        }

        if (def.MainMenuChoice is not { } menuSlot)
        {
            Log.Debug("[GSX] Service {Service} has no fixed main menu slot; relying on menu choice replay", cmd.Service);
            return;
        }

        var actionLabel = cmd.TargetState == GsxServiceState.Callable
            ? $"Disconnected GSX {cmd.Service}"
            : $"Synced GSX {cmd.Service}";
        EnqueueSlaveMenuAction(menuSlot, actionLabel, isSubmenuEligible: false);
    }

    private void BroadcastStateSnapshot()
    {
        GsxStateSnapshotPacket snapshot;
        lock (_gate)
        {
            if (!_masterSwitch.IsMaster || !ComputeIsActiveLocked()) return;
            var entries = GsxVars.Services
                .Select(s => new GsxServiceStateEntry(
                    s.Service,
                    _localServiceStates.TryGetValue(s.Service, out var st) ? st : GsxServiceState.Unknown))
                .ToArray();

            snapshot = new(entries, _localJetway, _localStairs, _localGpuConnected, _localFuelHoseConnected, _localPushbackStatus);
        }

        _net.SendAll(snapshot, unreliable: false);
    }

    private void OnRemoteStateSnapshot(GsxStateSnapshotPacket snapshot)
    {
        if (!IsSlaveSyncActive()) return;

        var actionsToQueue = new List<(int Slot, string Label)>();
        var now = _options.TimeProvider.GetUtcNow();

        lock (_gate)
        {
            _lastMasterStateSnapshot = snapshot;

            foreach (var entry in snapshot.Services)
            {
                if (!GsxVars.ServiceById.TryGetValue(entry.Service, out var def)) continue;
                if (def.MainMenuChoice is not { } slot) continue;
                if (def.IsPushback && !_options.AllowSlavePushback) continue;

                _localServiceStates.TryGetValue(entry.Service, out var localState);
                if (localState is GsxServiceState.Unknown or GsxServiceState.NotAvailable or GsxServiceState.Bypassed)
                    continue;

                if (_lastReconcileTriggerUtc.TryGetValue(entry.Service, out var lastTrig) &&
                    now - lastTrig < _options.ReconcileTriggerCooldown)
                {
                    continue;
                }

                // Case 1: Master has service active (Requested/Performing) or toggle equipment connected,
                //         while Slave is idle/Callable -> start/connect on Slave (covers late join & missed triggers!)
                var masterActive = entry.State is GsxServiceState.Requested or GsxServiceState.Performing ||
                                   (def.IsToggleEquipment && IsRemoteEquipmentConnected(def, snapshot, entry.State));
                var slaveActive = localState is GsxServiceState.Requested or GsxServiceState.Performing ||
                                  (def.IsToggleEquipment && IsLocalEquipmentConnectedLocked(def, localState));

                if (masterActive && !slaveActive && localState == GsxServiceState.Callable)
                {
                    _lastReconcileTriggerUtc[entry.Service] = now;
                    actionsToQueue.Add((slot, $"Reconciled GSX {entry.Service}"));
                }
                // Case 2: Master disconnected toggle equipment (Jetway/Stairs/GPU) while Slave is still connected -> disconnect!
                else if (def.IsToggleEquipment && !masterActive && entry.State == GsxServiceState.Callable && slaveActive)
                {
                    _lastReconcileTriggerUtc[entry.Service] = now;
                    actionsToQueue.Add((slot, $"Reconciled GSX {entry.Service} disconnect"));
                }
            }
        }

        foreach (var (slot, label) in actionsToQueue)
        {
            Log.Information("[GSX] State reconciliation queuing menu #{Slot}: {Label}", slot + 1, label);
            EnqueueSlaveMenuAction(slot, label, isSubmenuEligible: false);
        }

        PublishStatus();
    }

    private bool IsLocalEquipmentConnectedLocked(GsxServiceDefinition def, GsxServiceState localState) => def.Service switch
    {
        GsxService.Jetways => _localJetway == 5 || localState is GsxServiceState.Requested or GsxServiceState.Performing,
        GsxService.Stairs => _localStairs == 5 || localState is GsxServiceState.Requested or GsxServiceState.Performing,
        GsxService.Gpu => _localGpuConnected || localState is GsxServiceState.Requested or GsxServiceState.Performing,
        _ => localState is GsxServiceState.Requested or GsxServiceState.Performing
    };

    private static bool IsRemoteEquipmentConnected(GsxServiceDefinition def, GsxStateSnapshotPacket snap, GsxServiceState state) => def.Service switch
    {
        GsxService.Jetways => snap.Jetway == 5 || state is GsxServiceState.Requested or GsxServiceState.Performing,
        GsxService.Stairs => snap.Stairs == 5 || state is GsxServiceState.Requested or GsxServiceState.Performing,
        GsxService.Gpu => snap.GpuConnected || state is GsxServiceState.Requested or GsxServiceState.Performing,
        _ => state is GsxServiceState.Requested or GsxServiceState.Performing
    };

    private void OnRemoteMenuChoice(GsxMenuChoicePacket pkt)
    {
        if (!IsSlaveSyncActive()) return;
        if (pkt.Choice is < 0 or > 9) return;

        // Protect against triggering Pushback (slot 4) when AllowSlavePushback is disabled
        if (!_options.AllowSlavePushback &&
            pkt.Choice == 4 &&
            string.IsNullOrEmpty(pkt.MenuTitle))
        {
            lock (_gate)
            {
                if (_localServiceStates.TryGetValue(GsxService.Pushback, out var pbState) &&
                    pbState == GsxServiceState.Callable)
                {
                    Log.Information("[GSX] Suppressed Slave main-menu pushback choice #5 (AllowSlavePushback=false)");
                    _lastAction = "Pushback driven by Master physics";
                    PublishStatus();
                    return;
                }
            }
        }

        var label = string.IsNullOrWhiteSpace(pkt.ItemLabel)
            ? $"Synced GSX menu #{pkt.Choice + 1}"
            : $"Synced GSX: {pkt.ItemLabel}";

        // Record reconcile cooldown for any service mapped to this main-menu slot so a fast
        // Host GsxStateSnapshot doesn't double-trigger while Slave's Couatl is still starting it.
        lock (_gate)
        {
            if (!_localMenuOpen)
            {
                var matchingSvc = GsxVars.Services.FirstOrDefault(s => s.MainMenuChoice == pkt.Choice);
                if (matchingSvc is not null)
                    _lastReconcileTriggerUtc[matchingSvc.Service] = _options.TimeProvider.GetUtcNow();
            }
        }

        EnqueueSlaveMenuAction(pkt.Choice, label, isSubmenuEligible: true);
    }

    private void OnRemoteControlVar(GsxControlVarPacket pkt)
    {
        if (!IsSlaveSyncActive()) return;

        // Pre-apply state check: avoid redundant writes if local LVar already matches
        lock (_gate)
        {
            if (_localControlVars.TryGetValue(pkt.Name, out var local) &&
                StateValueComparer.AreEqual(local, pkt.Value, StateValueComparer.DefaultEpsilon))
            {
                return;
            }

            _localControlVars[pkt.Name] = pkt.Value;
        }

        var formatted = pkt.Value.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
        _sim.Execute($"{formatted} (>{pkt.Name})");
    }

    private void EnqueueSlaveMenuAction(int choice, string summary, bool isSubmenuEligible)
    {
        var shouldStart = false;
        lock (_gate)
        {
            _slaveCommandQueue.Enqueue(() => ExecuteSlaveMenuSelection(choice, summary, isSubmenuEligible));
            if (!_slaveQueueRunning)
            {
                _slaveQueueRunning = true;
                shouldStart = true;
            }
        }

        if (shouldStart)
            DrainNextSlaveCommand();
    }

    private void DrainNextSlaveCommand()
    {
        Action? next;
        lock (_gate)
        {
            if (_slaveCommandQueue.Count == 0)
            {
                _slaveQueueRunning = false;
                return;
            }

            next = _slaveCommandQueue.Dequeue();
        }

        next();
    }

    private void ExecuteSlaveMenuSelection(int choice, string summary, bool isSubmenuEligible)
    {
        if (!IsSlaveSyncActive())
        {
            ClearSlaveQueue();
            return;
        }

        bool menuAlreadyOpen;
        lock (_gate) menuAlreadyOpen = _localMenuOpen;

        // Smart submenu check: if Slave's GSX menu is already open (e.g. a submenu popped up
        // for operator/gate/fluid choice), send the choice directly without writing MENU_OPEN=1,
        // which would otherwise close or reset the active submenu.
        if (isSubmenuEligible && menuAlreadyOpen)
        {
            _sim.Execute($"{choice} (>{GsxVars.MenuChoice})");
            lock (_gate) _lastAction = summary;
            PublishStatus();

            _queueTimer.Disposable = _options.Scheduler.Schedule(_options.CommandSpacing, DrainNextSlaveCommand);
            return;
        }

        // Step 1: Open GSX menu
        _sim.Execute($"1 (>{GsxVars.MenuOpen})");

        // Step 2: After menu settle delay, select choice, then space before next queued command
        _queueTimer.Disposable = _options.Scheduler.Schedule(_options.MenuOpenDelay, () =>
        {
            if (!IsSlaveSyncActive())
            {
                ClearSlaveQueue();
                return;
            }

            _sim.Execute($"{choice} (>{GsxVars.MenuChoice})");
            lock (_gate) _lastAction = summary;
            PublishStatus();

            _queueTimer.Disposable = _options.Scheduler.Schedule(_options.CommandSpacing, DrainNextSlaveCommand);
        });
    }

    private void ClearSlaveQueue()
    {
        lock (_gate)
        {
            _slaveCommandQueue.Clear();
            _slaveQueueRunning = false;
        }

        _queueTimer.Disposable = Disposable.Empty;
    }

    private void UpdateActivationAndGuards()
    {
        bool shouldApplySlaveGuards;
        bool guardsCurrentlyApplied;

        lock (_gate)
        {
            var isActive = ComputeIsActiveLocked();
            shouldApplySlaveGuards = isActive && !_masterSwitch.IsMaster;
            guardsCurrentlyApplied = _slaveGuardsApplied;
        }

        if (shouldApplySlaveGuards && !guardsCurrentlyApplied)
            ApplySlaveGuards();
        else if (!shouldApplySlaveGuards && guardsCurrentlyApplied)
            RestoreSlaveGuards();

        if (!shouldApplySlaveGuards)
            ClearSlaveQueue();

        PublishStatus();
    }

    private void ApplySlaveGuards()
    {
        lock (_gate)
        {
            if (_slaveGuardsApplied) return;
            _slaveGuardsApplied = true;
        }

        Log.Information("[GSX] Applying Slave conflict guards (disabling local GSX fuel/payload/doors automation & pushback full-freeze)");
        _sim.Execute($"0 (>{GsxVars.AutomationFuel})");
        _sim.Execute($"0 (>{GsxVars.AutomationPayload})");
        _sim.Execute($"0 (>{GsxVars.AutomationDoors})");
        _sim.Execute($"0 (>{GsxVars.SettingsProgressRefuel})");
        // Always disable Slave Couatl pushback full-freeze so Master's Physics stream drives aircraft position cleanly
        // even when visual Slave pushback tug/crews are active.
        _sim.Execute($"0 (>{GsxVars.SettingsPushbackFullFreeze})");
    }

    private void RestoreSlaveGuards()
    {
        KeyValuePair<string, double>[] toRestore;
        lock (_gate)
        {
            if (!_slaveGuardsApplied) return;
            _slaveGuardsApplied = false;
            toRestore = _savedGuardValues.ToArray();
        }

        if (toRestore.Length == 0) return;

        Log.Information("[GSX] Restoring Slave GSX automation settings ({Count} vars)", toRestore.Length);
        foreach (var (name, value) in toRestore)
        {
            var formatted = value.ToString("G15", System.Globalization.CultureInfo.InvariantCulture);
            _sim.Execute($"{formatted} (>{name})");
        }
    }

    private bool ComputeBothHaveGsxLocked() =>
        _options.Enabled &&
        _localCouatlStarted &&
        _connectedPeerIds.Count > 0 &&
        _remotePeers.Values.Any(p => p.HasGsx);

    private bool HasVersionMismatchLocked(out string pairKey)
    {
        var localVer = FormatVersion(_localMajor, _localMinor, _localBuild);
        var gsxRemote = _remotePeers.Values.FirstOrDefault(p => p.HasGsx);
        var remoteVer = gsxRemote is not null
            ? FormatVersion(gsxRemote.Major, gsxRemote.Minor, gsxRemote.Build)
            : string.Empty;

        pairKey = $"{localVer}|{remoteVer}";
        return ComputeBothHaveGsxLocked() &&
               !string.IsNullOrEmpty(localVer) &&
               !string.IsNullOrEmpty(remoteVer) &&
               !string.Equals(localVer, remoteVer, StringComparison.Ordinal);
    }

    private bool ComputeIsActiveLocked()
    {
        if (!ComputeBothHaveGsxLocked()) return false;
        if (HasVersionMismatchLocked(out var pair))
            return _versionMismatchAccepted && string.Equals(_acceptedVersionPair, pair, StringComparison.Ordinal);
        return true;
    }

    private bool IsHostSyncActive()
    {
        lock (_gate) return _masterSwitch.IsMaster && ComputeIsActiveLocked();
    }

    private bool IsSlaveSyncActive()
    {
        lock (_gate) return !_masterSwitch.IsMaster && ComputeIsActiveLocked();
    }

    private void PublishStatus()
    {
        GsxStatus status;
        lock (_gate)
        {
            var localVer = FormatVersion(_localMajor, _localMinor, _localBuild);
            var gsxRemote = _remotePeers.Values.FirstOrDefault(p => p.HasGsx);
            var remoteAvailable = gsxRemote is not null;
            var remoteVer = gsxRemote is not null
                ? FormatVersion(gsxRemote.Major, gsxRemote.Minor, gsxRemote.Build)
                : string.Empty;

            var mismatch = HasVersionMismatchLocked(out var pair);
            var accepted = mismatch && _versionMismatchAccepted && string.Equals(_acceptedVersionPair, pair, StringComparison.Ordinal);
            var requiresApproval = mismatch && !accepted;
            var isActive = ComputeIsActiveLocked();
            var stateDiff = EvaluateStateMismatchLocked();

            status = new(
                _localCouatlStarted,
                localVer,
                remoteAvailable,
                remoteVer,
                isActive,
                mismatch,
                requiresApproval,
                accepted,
                _lastAction,
                StatesInSync: stateDiff is null,
                StateMismatchSummary: stateDiff);
        }

        _status.OnNext(status);
    }

    private string? EvaluateStateMismatchLocked()
    {
        if (_masterSwitch.IsMaster || !ComputeIsActiveLocked() || _lastMasterStateSnapshot is null)
            return null;

        var diffs = new List<string>();
        foreach (var entry in _lastMasterStateSnapshot.Services)
        {
            if (!GsxVars.ServiceById.TryGetValue(entry.Service, out var def)) continue;
            if (def.IsPushback && !_options.AllowSlavePushback) continue;
            if (!_localServiceStates.TryGetValue(entry.Service, out var localState)) continue;
            if (entry.State == GsxServiceState.Unknown || localState == GsxServiceState.Unknown) continue;

            var masterActive = entry.State is GsxServiceState.Requested or GsxServiceState.Performing ||
                               (def.IsToggleEquipment && IsRemoteEquipmentConnected(def, _lastMasterStateSnapshot, entry.State));
            var slaveActive = localState is GsxServiceState.Requested or GsxServiceState.Performing ||
                              (def.IsToggleEquipment && IsLocalEquipmentConnectedLocked(def, localState));

            if (masterActive != slaveActive)
                diffs.Add(entry.Service.ToString());
        }

        return diffs.Count > 0 ? $"Reconciling {string.Join(", ", diffs)}" : null;
    }

    private static string FormatVersion(int major, int minor, int build) =>
        major == 0 && minor == 0 && build == 0 ? string.Empty : $"{major}.{minor}.{build}";

    private sealed record PeerGsxInfo(bool HasGsx, int Major, int Minor, int Build);

    internal readonly record struct GsxServiceStateEntry(GsxService Service, GsxServiceState State);

    internal sealed record GsxStateSnapshotPacket(
        GsxServiceStateEntry[] Services,
        int Jetway,
        int Stairs,
        bool GpuConnected,
        bool FuelHoseConnected,
        int PushbackStatus)
    {
        public sealed class Codec : IPacketCodec<GsxStateSnapshotPacket>
        {
            public void Encode(GsxStateSnapshotPacket p, BinaryWriter bw)
            {
                bw.Write(p.Services.Length);
                foreach (var s in p.Services)
                {
                    bw.Write((byte)s.Service);
                    bw.Write((int)s.State);
                }
                bw.Write(p.Jetway);
                bw.Write(p.Stairs);
                bw.Write(p.GpuConnected);
                bw.Write(p.FuelHoseConnected);
                bw.Write(p.PushbackStatus);
            }

            public GsxStateSnapshotPacket Decode(BinaryReader br)
            {
                var count = br.ReadInt32();
                var arr = new GsxServiceStateEntry[count];
                for (var i = 0; i < count; i++)
                    arr[i] = new((GsxService)br.ReadByte(), (GsxServiceState)br.ReadInt32());
                return new(arr, br.ReadInt32(), br.ReadInt32(), br.ReadBoolean(), br.ReadBoolean(), br.ReadInt32());
            }
        }
    }

    internal sealed record GsxCapabilities(string PeerId, bool HasGsx, int Major, int Minor, int Build, bool RequestReply = false)
    {
        public sealed class Codec : IPacketCodec<GsxCapabilities>
        {
            public void Encode(GsxCapabilities packet, BinaryWriter bw)
            {
                bw.Write(packet.PeerId);
                bw.Write(packet.HasGsx);
                bw.Write(packet.Major);
                bw.Write(packet.Minor);
                bw.Write(packet.Build);
                bw.Write(packet.RequestReply);
            }

            public GsxCapabilities Decode(BinaryReader br) =>
                new(br.ReadString(), br.ReadBoolean(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadBoolean());
        }
    }

    internal sealed record GsxServiceCommand(GsxService Service, GsxServiceState TargetState)
    {
        public sealed class Codec : IPacketCodec<GsxServiceCommand>
        {
            public void Encode(GsxServiceCommand packet, BinaryWriter bw)
            {
                bw.Write((byte)packet.Service);
                bw.Write((int)packet.TargetState);
            }

            public GsxServiceCommand Decode(BinaryReader br) =>
                new((GsxService)br.ReadByte(), (GsxServiceState)br.ReadInt32());
        }
    }

    internal sealed record GsxMenuChoicePacket(int Choice, string MenuTitle, string ItemLabel)
    {
        public sealed class Codec : IPacketCodec<GsxMenuChoicePacket>
        {
            public void Encode(GsxMenuChoicePacket packet, BinaryWriter bw)
            {
                bw.Write(packet.Choice);
                bw.Write(packet.MenuTitle);
                bw.Write(packet.ItemLabel);
            }

            public GsxMenuChoicePacket Decode(BinaryReader br) =>
                new(br.ReadInt32(), br.ReadString(), br.ReadString());
        }
    }

    internal sealed record GsxControlVarPacket(string Name, double Value)
    {
        public sealed class Codec : IPacketCodec<GsxControlVarPacket>
        {
            public void Encode(GsxControlVarPacket packet, BinaryWriter bw)
            {
                bw.Write(packet.Name);
                bw.Write(packet.Value);
            }

            public GsxControlVarPacket Decode(BinaryReader br) =>
                new(br.ReadString(), br.ReadDouble());
        }
    }
}
