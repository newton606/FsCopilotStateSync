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
    private readonly Queue<Action> _slaveCommandQueue = new();

    private bool _localCouatlStarted;
    private bool _localMenuOpen;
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

        _d.Add(_queueTimer);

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
                Log.Information("[GSX] Local Couatl status changed: {Started}", started);
                BroadcastCapabilities();
                UpdateActivationAndGuards();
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

        // 3. Watch GSX service state telemetry (Host emits transitions; Slave checks before triggering)
        foreach (var svc in GsxVars.Services)
        {
            var def = svc;
            WatchLocalDouble(def.StateLVar, v => OnLocalServiceStateChanged(def, (GsxServiceState)(int)Math.Round(v)));
        }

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
    }

    public void Dispose()
    {
        RestoreSlaveGuards();
        _d.Dispose();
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
            SendControlVarsSnapshot();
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
        {
            BroadcastCapabilities();
            UpdateActivationAndGuards();
        }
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

        // When GSX sync becomes active, Master pushes current safe control vars (gate, pax, etc.)
        if (becameActive && _masterSwitch.IsMaster)
            SendControlVarsSnapshot();
    }

    private void OnLocalServiceStateChanged(GsxServiceDefinition def, GsxServiceState newState)
    {
        GsxServiceState prevState;
        bool shouldEmit;

        lock (_gate)
        {
            var hadPrev = _localServiceStates.TryGetValue(def.Service, out prevState);
            _localServiceStates[def.Service] = newState;

            var withinMenuWindow = _options.TimeProvider.GetUtcNow() - _lastMasterMenuChoiceUtc
                                   <= _options.MenuToServiceCorrelationWindow;

            // Emit when Master initiates a service (genuine state transition into Requested or Performing)
            // without a menu choice having already just forwarded the exact same user click.
            var startedTransition = hadPrev && (
                (newState == GsxServiceState.Requested && prevState != GsxServiceState.Requested && prevState != GsxServiceState.Performing) ||
                (newState == GsxServiceState.Performing && prevState is GsxServiceState.Callable or GsxServiceState.Completed));

            shouldEmit = _masterSwitch.IsMaster
                         && ComputeIsActiveLocked()
                         && startedTransition
                         && !withinMenuWindow;
        }

        if (!shouldEmit) return;

        Log.Debug("[GSX] Host service transition {Service}: {Prev} -> {New}", def.Service, prevState, newState);
        lock (_gate) _lastAction = $"Host started GSX {def.Service}";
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

        // State-check-before-trigger: skip if Slave's GSX is already requested/performing this service
        lock (_gate)
        {
            if (_localServiceStates.TryGetValue(cmd.Service, out var localState) &&
                localState is GsxServiceState.Requested or GsxServiceState.Performing)
            {
                Log.Debug("[GSX] Slave already in state {State} for {Service}; skipping trigger", localState, cmd.Service);
                return;
            }
        }

        if (def.MainMenuChoice is not { } menuSlot)
        {
            Log.Debug("[GSX] Service {Service} has no fixed main menu slot; relying on menu choice replay", cmd.Service);
            return;
        }

        EnqueueSlaveMenuAction(menuSlot, $"Synced GSX {cmd.Service}", isSubmenuEligible: false);
    }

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

        Log.Information("[GSX] Applying Slave conflict guards (disabling local GSX fuel/payload/doors automation)");
        _sim.Execute($"0 (>{GsxVars.AutomationFuel})");
        _sim.Execute($"0 (>{GsxVars.AutomationPayload})");
        _sim.Execute($"0 (>{GsxVars.AutomationDoors})");
        _sim.Execute($"0 (>{GsxVars.SettingsProgressRefuel})");

        if (!_options.AllowSlavePushback)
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

            status = new(
                _localCouatlStarted,
                localVer,
                remoteAvailable,
                remoteVer,
                isActive,
                mismatch,
                requiresApproval,
                accepted,
                _lastAction);
        }

        _status.OnNext(status);
    }

    private static string FormatVersion(int major, int minor, int build) =>
        major == 0 && minor == 0 && build == 0 ? string.Empty : $"{major}.{minor}.{build}";

    private sealed record PeerGsxInfo(bool HasGsx, int Major, int Minor, int Build);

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
