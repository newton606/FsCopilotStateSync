namespace FsCopilot.Simulation.Fbw;

using Connection;
using Network;

public sealed record FbwDualControlStatus(
    bool IsSupportedAircraft,
    bool IsEnabled,
    PilotSeat LocalSeat,
    SidestickPriority Priority,
    bool PriorityLatched,
    bool DualInputActive,
    FbwAudioAlert LastAlert,
    bool LocalPriorityButtonDown = false,
    bool RemoteInputActive = false)
{
    public static readonly FbwDualControlStatus Initial = new(
        false, false, PilotSeat.Captain, SidestickPriority.None, false, false, FbwAudioAlert.None);
}

/// <summary>
/// Networked Airbus FBW Dual-Input &amp; Sidestick Priority service:
///   - Intercepts local hardware sidestick/rudder axes via SimConnect HIGHEST_MASKABLE when enabled
///   - Streams non-host pilot inputs at 40 Hz over unreliable sequenced UDP to the physics host
///   - Runs DualInputMixer on the physics host and injects combined/prioritized axes at STANDARD priority
///   - Broadcasts priority/dual-input state &amp; alerts to both pilots (and optionally hands over physics
///     hosting automatically when the non-host pilot latches Priority for zero-latency flare/landing)
/// </summary>
public sealed class FbwDualControlService : IDisposable
{
    public const string ElevatorAxisEvent = "AXIS_ELEVATOR_SET";
    public const string AileronAxisEvent = "AXIS_AILERONS_SET";
    public const string RudderAxisEvent = "AXIS_RUDDER_SET";

    public const string YokePitchSimVar = "A:YOKE Y POSITION";
    public const string YokeRollSimVar = "A:YOKE X POSITION";
    public const string RudderPedalSimVar = "A:RUDDER PEDAL POSITION";

    public const string FenixCaptPriorityPb = "L:S_FC_CAPT_INST_DISCONNECT";
    public const string FenixFoPriorityPb = "L:S_FC_FO_INST_DISCONNECT";

    private readonly ISimClient _sim;
    private readonly INetwork _net;
    private readonly MasterSwitch _masterSwitch;
    private readonly FbwDualInputOptions _options;
    private readonly DualInputMixer _mixer;
    private readonly CompositeDisposable _d = new();
    private readonly SerialDisposable _axisCaptureSubs = new();
    private readonly BehaviorSubject<FbwDualControlStatus> _status = new(FbwDualControlStatus.Initial);
    private readonly Subject<FbwAudioAlert> _alerts = new();
    private readonly Lock _gate = new();

    private string _currentAircraft = string.Empty;
    private bool _isSupportedAircraft;
    private bool _isEnabled;
    private bool _hasConnectedPeers;
    private bool _seatCustomized;
    private PilotSeat _localSeat = PilotSeat.Captain;

    private bool _hasMaskedAxisSignal;
    private bool _loggedYokeFallback;
    private bool _loggedRemoteRx;
    private bool _wasInjectingFallback;
    private double _localPitch;
    private double _localRoll;
    private double _localRudder;
    private bool _localPriorityPb;

    private AxisSample _remoteSample = AxisSample.Neutral;
    private PilotSeat _remoteSeat = PilotSeat.FirstOfficer;
    private DateTimeOffset? _remoteLastSeenUtc;
    private uint _txSeq;

    private SidestickPriority _lastPriority = SidestickPriority.None;
    private bool _lastLatched;
    private bool _lastDualInput;
    private FbwAudioAlert _lastAlert = FbwAudioAlert.None;

    public IObservable<FbwDualControlStatus> Status => _status.AsObservable();
    public FbwDualControlStatus CurrentStatus => _status.Value;
    public IObservable<FbwAudioAlert> Alerts => _alerts.AsObservable();

    public FbwDualControlService(ISimClient sim, INetwork net, MasterSwitch masterSwitch)
        : this(sim, net, masterSwitch, FbwDualInputOptions.Default)
    {
    }

    public FbwDualControlService(
        ISimClient sim,
        INetwork net,
        MasterSwitch masterSwitch,
        FbwDualInputOptions options)
    {
        _sim = sim;
        _net = net;
        _masterSwitch = masterSwitch;
        _options = options;
        _mixer = new(options);

        _net.RegisterPacket<FbwPilotInputPacket, FbwPilotInputPacket.Codec>();
        _net.RegisterPacket<FbwPriorityStatePacket, FbwPriorityStatePacket.Codec>();
        _net.RegisterPacket<FbwTogglePacket, FbwTogglePacket.Codec>();

        _d.Add(_axisCaptureSubs);
        _d.Add(_sim.Aircraft.Subscribe(OnAircraftChanged));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => OnRoleChanged()));
        _d.Add(_net.Stream<FbwPilotInputPacket>().Subscribe(OnRemotePilotInput));
        _d.Add(_net.Stream<FbwPriorityStatePacket>().Subscribe(OnRemotePriorityState));
        _d.Add(_net.Stream<FbwTogglePacket>().Subscribe(OnRemoteToggle));

        if (_options.SendInterval > TimeSpan.Zero)
        {
            _d.Add(Observable.Interval(_options.SendInterval, _options.Scheduler)
                .Subscribe(_ => Tick()));
        }
    }

    public void Dispose()
    {
        _d.Dispose();
        _alerts.OnCompleted();
        _alerts.Dispose();
        _status.OnCompleted();
        _status.Dispose();
    }

    public void SetEnabled(bool enabled) => SetEnabledInternal(enabled, broadcast: true);

    private void SetEnabledInternal(bool enabled, bool broadcast)
    {
        bool hasPeers;
        lock (_gate)
        {
            if (_isEnabled == enabled) return;
            _isEnabled = enabled;
            hasPeers = _hasConnectedPeers;
            _mixer.Reset();
            _hasMaskedAxisSignal = false;
            _loggedYokeFallback = false;
            _loggedRemoteRx = false;
            _wasInjectingFallback = false;
            _remoteSample = AxisSample.Neutral;
            _remoteLastSeenUtc = null;
            _localPriorityPb = false;
            _lastPriority = SidestickPriority.None;
            _lastLatched = false;
            _lastDualInput = false;
        }

        Log.Information("[FBW] Airbus FBW Dual-Input {State} (Aircraft={Aircraft}, Role={Role}, Seat={Seat})",
            enabled ? "ENABLED" : "DISABLED",
            _currentAircraft,
            _masterSwitch.IsMaster ? "Host" : "Slave",
            _localSeat);

        UpdateAxisCaptureSubscription();
        if (broadcast && hasPeers)
            _net.SendAll(new FbwTogglePacket(enabled), unreliable: false);

        PublishStatus();
    }

    private void OnRemoteToggle(FbwTogglePacket pkt)
    {
        Log.Information("[FBW] Peer {Action} Airbus FBW Dual-Input; synchronizing local state",
            pkt.Enabled ? "enabled" : "disabled");
        SetEnabledInternal(pkt.Enabled, broadcast: false);
    }

    public void SetSeat(PilotSeat seat)
    {
        lock (_gate)
        {
            _seatCustomized = true;
            if (_localSeat == seat) return;
            _localSeat = seat;
            _remoteSeat = seat == PilotSeat.Captain ? PilotSeat.FirstOfficer : PilotSeat.Captain;
            _mixer.Reset();
        }

        UpdateAxisCaptureSubscription();
        PublishStatus();
    }

    /// <summary>
    /// Sets local Sidestick Priority Takeover Pushbutton pressed/released state (bindable to cockpit PB or UI).
    /// </summary>
    public void SetLocalPriorityButton(bool pressed)
    {
        bool changed;
        lock (_gate)
        {
            changed = _localPriorityPb != pressed;
            _localPriorityPb = pressed;
        }

        if (changed)
            Log.Information("[FBW] Local Sidestick Priority PB: {State} (Seat={Seat})", pressed ? "PRESSED" : "RELEASED", _localSeat);

        Tick();
        if (changed) PublishStatus();
    }

    /// <summary>
    /// Toggles local Sidestick Priority Takeover hold from the UI button.
    /// </summary>
    public void ToggleLocalPriorityButton()
    {
        bool next;
        lock (_gate) next = !_localPriorityPb;
        SetLocalPriorityButton(next);
    }

    /// <summary>
    /// Executes one control-loop cycle (also callable directly in deterministic unit tests).
    /// </summary>
    public void Tick()
    {
        bool enabled;
        bool hasPeers;
        bool isMaster;
        PilotSeat localSeat;
        AxisSample localSample;

        lock (_gate)
        {
            enabled = _isEnabled;
            hasPeers = _hasConnectedPeers;
            isMaster = _masterSwitch.IsMaster;
            localSeat = _localSeat;
            localSample = new(_localPitch, _localRoll, _localRudder, _localPriorityPb);
        }

        if (!enabled) return;

        // Non-host pilot streams raw stick + priority PB to physics host
        if (!isMaster)
        {
            if (!hasPeers) return;
            var seq = Interlocked.Increment(ref _txSeq);
            _net.SendAll(new FbwPilotInputPacket(
                (byte)localSeat,
                (short)AxisSample.To16k(localSample.Pitch),
                (short)AxisSample.To16k(localSample.Roll),
                (short)AxisSample.To16k(localSample.Rudder),
                localSample.PriorityButtonDown,
                seq), unreliable: true);
            return;
        }

        // Physics host mixes Captain + First Officer inputs and injects effective axes into MSFS
        DualInputMixResult mix;
        bool stateChanged;
        bool triggerPhysicsHandover = false;
        bool shouldTransmitAxes;

        lock (_gate)
        {
            var cpt = localSeat == PilotSeat.Captain ? localSample : _remoteSample;
            var fo = localSeat == PilotSeat.FirstOfficer ? localSample : _remoteSample;
            var remoteSeat = localSeat == PilotSeat.Captain ? PilotSeat.FirstOfficer : PilotSeat.Captain;

            mix = _mixer.Mix(cpt, fo, _remoteLastSeenUtc, remoteSeat);

            stateChanged = mix.Priority != _lastPriority ||
                           mix.PriorityLatched != _lastLatched ||
                           mix.DualInputActive != _lastDualInput ||
                           mix.Alert != FbwAudioAlert.None;

            // Optional seamless physics-host handover when remote pilot latches Priority
            if (_options.AutoTransferPhysicsOnPriorityLatch &&
                mix.PriorityLatched && !_lastLatched && hasPeers)
            {
                var remotePriority = remoteSeat == PilotSeat.FirstOfficer
                    ? SidestickPriority.FirstOfficer
                    : SidestickPriority.Captain;
                if (mix.Priority == remotePriority)
                    triggerPhysicsHandover = true;
            }

            // When SimConnect masking IS intercepting Host's hardware stick, always transmit mixed output.
            // In MSFS 2024 Yoke-SimVar fallback mode (no masked events), ONLY inject when remote pilot is
            // actively deflecting or holding Priority (plus one final release frame), so we NEVER zero-lock
            // or fight Host's native stick while remote is neutral!
            var remoteFresh = _remoteLastSeenUtc is { } lastSeen &&
                              (_options.TimeProvider.GetUtcNow() - lastSeen) <= _options.RemoteInputTimeout;
            var remoteDeflected = remoteFresh && (
                Math.Abs(_remoteSample.Pitch) > _options.Deadzone ||
                Math.Abs(_remoteSample.Roll) > _options.Deadzone ||
                Math.Abs(_remoteSample.Rudder) > _options.Deadzone ||
                _remoteSample.PriorityButtonDown ||
                mix.Priority == (remoteSeat == PilotSeat.FirstOfficer ? SidestickPriority.FirstOfficer : SidestickPriority.Captain));

            if (_hasMaskedAxisSignal)
            {
                shouldTransmitAxes = true;
            }
            else if (remoteDeflected)
            {
                shouldTransmitAxes = true;
                _wasInjectingFallback = true;
            }
            else if (_wasInjectingFallback)
            {
                // Send one clean frame restoring local stick position after remote releases
                shouldTransmitAxes = true;
                _wasInjectingFallback = false;
            }
            else
            {
                shouldTransmitAxes = false;
            }

            _lastPriority = mix.Priority;
            _lastLatched = mix.PriorityLatched;
            _lastDualInput = mix.DualInputActive;
            if (mix.Alert != FbwAudioAlert.None)
                _lastAlert = mix.Alert;
        }

        if (shouldTransmitAxes)
        {
            _sim.TransmitAxis(ElevatorAxisEvent, mix.Pitch16k);
            _sim.TransmitAxis(AileronAxisEvent, mix.Roll16k);
            _sim.TransmitAxis(RudderAxisEvent, mix.Rudder16k);
        }

        if (mix.Alert != FbwAudioAlert.None)
            _alerts.OnNext(mix.Alert);

        if (stateChanged && hasPeers)
        {
            _net.SendAll(new FbwPriorityStatePacket(
                (byte)mix.Priority,
                mix.PriorityLatched,
                mix.DualInputActive,
                (byte)mix.Alert,
                triggerPhysicsHandover), unreliable: false);
        }

        if (stateChanged)
            PublishStatus();
    }

    private void OnAircraftChanged(string aircraft)
    {
        var supported = !string.IsNullOrWhiteSpace(aircraft) && _options.AircraftMatcher(aircraft);
        lock (_gate)
        {
            _currentAircraft = aircraft ?? string.Empty;
            _isSupportedAircraft = supported;
        }
        UpdateAxisCaptureSubscription();
        PublishStatus();
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        bool shouldBroadcastEnabled;
        lock (_gate)
        {
            var wasConnected = _hasConnectedPeers;
            _hasConnectedPeers = peers.Count > 0;
            shouldBroadcastEnabled = !wasConnected && _hasConnectedPeers && _isEnabled && _masterSwitch.IsMaster;
            if (!_hasConnectedPeers)
            {
                _remoteSample = AxisSample.Neutral;
                _remoteLastSeenUtc = null;
                _loggedRemoteRx = false;
            }
        }

        if (shouldBroadcastEnabled)
            _net.SendAll(new FbwTogglePacket(true), unreliable: false);

        PublishStatus();
    }

    private void OnRoleChanged()
    {
        // Default Captain = Master, First Officer = Slave unless seat was explicitly selected
        lock (_gate)
        {
            if (!_seatCustomized)
            {
                _localSeat = _masterSwitch.IsMaster ? PilotSeat.Captain : PilotSeat.FirstOfficer;
                _remoteSeat = _localSeat == PilotSeat.Captain ? PilotSeat.FirstOfficer : PilotSeat.Captain;
            }
            _mixer.Reset();
        }

        UpdateAxisCaptureSubscription();
        PublishStatus();
    }

    private void UpdateAxisCaptureSubscription()
    {
        bool enabled;
        string aircraft;
        PilotSeat seat;
        lock (_gate)
        {
            enabled = _isEnabled;
            aircraft = _currentAircraft;
            seat = _localSeat;
        }

        if (!enabled)
        {
            _axisCaptureSubs.Disposable = Disposable.Empty;
            return;
        }

        var subs = new CompositeDisposable
        {
            // 1. Primary: SimConnect masked axis events (blocks raw stick from bypassing mixer when emitted)
            _sim.StreamMaskedAxis(ElevatorAxisEvent).Subscribe(v =>
            {
                lock (_gate)
                {
                    if (!_hasMaskedAxisSignal)
                        Log.Information("[FBW] Capturing local sidestick via SimConnect masked axis events");
                    _hasMaskedAxisSignal = true;
                    _localPitch = AxisSample.From16k(v);
                }
            }),
            _sim.StreamMaskedAxis(AileronAxisEvent).Subscribe(v =>
            {
                lock (_gate)
                {
                    _hasMaskedAxisSignal = true;
                    _localRoll = AxisSample.From16k(v);
                }
            }),
            _sim.StreamMaskedAxis(RudderAxisEvent).Subscribe(v =>
            {
                lock (_gate)
                {
                    _hasMaskedAxisSignal = true;
                    _localRudder = AxisSample.From16k(v);
                }
            }),

            // 2. Fallback for MSFS 2024 native Input Actions & external-FBW aircraft (e.g. Fenix):
            //    read A:YOKE Y/X POSITION and A:RUDDER PEDAL POSITION (-1..+1, inverted to match AXIS_*_SET polarity).
            _sim.Stream(YokePitchSimVar, "Position").Subscribe(raw =>
            {
                if (!StateValueComparer.TryToDouble(raw, out var d)) return;
                lock (_gate)
                {
                    if (_hasMaskedAxisSignal) return;
                    if (_wasInjectingFallback) return; // avoid reading back our own injected axis on Host
                    if (!_loggedYokeFallback && Math.Abs(d) > _options.Deadzone)
                    {
                        _loggedYokeFallback = true;
                        Log.Information("[FBW] Capturing local sidestick via MSFS 2024 Yoke SimVar fallback");
                    }
                    _localPitch = Math.Clamp(-d, -1.0, 1.0);
                }
            }),
            _sim.Stream(YokeRollSimVar, "Position").Subscribe(raw =>
            {
                if (!StateValueComparer.TryToDouble(raw, out var d)) return;
                lock (_gate)
                {
                    if (_hasMaskedAxisSignal || _wasInjectingFallback) return;
                    _localRoll = Math.Clamp(-d, -1.0, 1.0);
                }
            }),
            _sim.Stream(RudderPedalSimVar, "Position").Subscribe(raw =>
            {
                if (!StateValueComparer.TryToDouble(raw, out var d)) return;
                lock (_gate)
                {
                    if (_hasMaskedAxisSignal || _wasInjectingFallback) return;
                    _localRudder = Math.Clamp(-d, -1.0, 1.0);
                }
            })
        };

        // 3. Wire Fenix cockpit Sidestick Priority Takeover PB (momentary counter: odd = pressed, even = released)
        if (aircraft.Contains("FNX", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("Fenix", StringComparison.OrdinalIgnoreCase))
        {
            var pbLVar = seat == PilotSeat.Captain ? FenixCaptPriorityPb : FenixFoPriorityPb;
            var hasBaseline = false;
            subs.Add(_sim.Stream(pbLVar, "Number").Subscribe(raw =>
            {
                if (!StateValueComparer.TryToDouble(raw, out var d)) return;
                var pressed = ((int)Math.Round(d) & 1) == 1;
                if (!hasBaseline)
                {
                    hasBaseline = true;
                    if (!pressed) return;
                }
                SetLocalPriorityButton(pressed);
            }));
        }

        _axisCaptureSubs.Disposable = subs;
    }

    private void OnRemotePilotInput(FbwPilotInputPacket pkt)
    {
        bool firstRx = false;
        lock (_gate)
        {
            if (!_isEnabled || !_masterSwitch.IsMaster) return;
            _remoteSeat = (PilotSeat)pkt.Seat;
            _remoteSample = new(
                AxisSample.From16k(pkt.Pitch16k),
                AxisSample.From16k(pkt.Roll16k),
                AxisSample.From16k(pkt.Rudder16k),
                pkt.PriorityDown);
            _remoteLastSeenUtc = _options.TimeProvider.GetUtcNow();
            if (!_loggedRemoteRx)
            {
                _loggedRemoteRx = true;
                firstRx = true;
            }
        }

        if (firstRx)
        {
            Log.Information("[FBW] Receiving live sidestick input stream from remote pilot (Seat={Seat})", (PilotSeat)pkt.Seat);
            PublishStatus();
        }
    }

    private void OnRemotePriorityState(FbwPriorityStatePacket pkt)
    {
        var alert = (FbwAudioAlert)pkt.Alert;
        var shouldTakePhysics = false;

        lock (_gate)
        {
            if (!_isEnabled || _masterSwitch.IsMaster) return;
            _lastPriority = (SidestickPriority)pkt.Priority;
            _lastLatched = pkt.Latched;
            _lastDualInput = pkt.DualInputActive;
            if (alert != FbwAudioAlert.None)
                _lastAlert = alert;

            shouldTakePhysics = pkt.RequestTakePhysicsHost;
        }

        if (alert != FbwAudioAlert.None)
            _alerts.OnNext(alert);

        if (shouldTakePhysics)
            _masterSwitch.TakeControl();

        PublishStatus();
    }

    private void PublishStatus()
    {
        FbwDualControlStatus status;
        lock (_gate)
        {
            var remoteActive = _remoteLastSeenUtc is { } lastSeen &&
                               (_options.TimeProvider.GetUtcNow() - lastSeen) <= _options.RemoteInputTimeout;
            status = new(
                _isSupportedAircraft,
                _isEnabled,
                _localSeat,
                _lastPriority,
                _lastLatched,
                _lastDualInput,
                _lastAlert,
                _localPriorityPb,
                remoteActive);
        }

        _status.OnNext(status);
    }

    internal sealed record FbwTogglePacket(bool Enabled)
    {
        public sealed class Codec : IPacketCodec<FbwTogglePacket>
        {
            public void Encode(FbwTogglePacket p, BinaryWriter bw) => bw.Write(p.Enabled);
            public FbwTogglePacket Decode(BinaryReader br) => new(br.ReadBoolean());
        }
    }

    internal sealed record FbwPilotInputPacket(
        byte Seat,
        short Pitch16k,
        short Roll16k,
        short Rudder16k,
        bool PriorityDown,
        uint Seq)
    {
        public sealed class Codec : IPacketCodec<FbwPilotInputPacket>
        {
            public void Encode(FbwPilotInputPacket p, BinaryWriter bw)
            {
                bw.Write(p.Seat);
                bw.Write(p.Pitch16k);
                bw.Write(p.Roll16k);
                bw.Write(p.Rudder16k);
                bw.Write(p.PriorityDown);
                bw.Write(p.Seq);
            }

            public FbwPilotInputPacket Decode(BinaryReader br) =>
                new(br.ReadByte(), br.ReadInt16(), br.ReadInt16(), br.ReadInt16(), br.ReadBoolean(), br.ReadUInt32());
        }
    }

    internal sealed record FbwPriorityStatePacket(
        byte Priority,
        bool Latched,
        bool DualInputActive,
        byte Alert,
        bool RequestTakePhysicsHost)
    {
        public sealed class Codec : IPacketCodec<FbwPriorityStatePacket>
        {
            public void Encode(FbwPriorityStatePacket p, BinaryWriter bw)
            {
                bw.Write(p.Priority);
                bw.Write(p.Latched);
                bw.Write(p.DualInputActive);
                bw.Write(p.Alert);
                bw.Write(p.RequestTakePhysicsHost);
            }

            public FbwPriorityStatePacket Decode(BinaryReader br) =>
                new(br.ReadByte(), br.ReadBoolean(), br.ReadBoolean(), br.ReadByte(), br.ReadBoolean());
        }
    }
}
