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
    FbwAudioAlert LastAlert)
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

    private bool _isSupportedAircraft;
    private bool _isEnabled;
    private bool _hasConnectedPeers;
    private bool _seatCustomized;
    private PilotSeat _localSeat = PilotSeat.Captain;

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

        _d.Add(_axisCaptureSubs);
        _d.Add(_sim.Aircraft.Subscribe(OnAircraftChanged));
        _d.Add(_net.Peers.Subscribe(OnPeersChanged));
        _d.Add(_masterSwitch.Master.DistinctUntilChanged().Subscribe(_ => OnRoleChanged()));
        _d.Add(_net.Stream<FbwPilotInputPacket>().Subscribe(OnRemotePilotInput));
        _d.Add(_net.Stream<FbwPriorityStatePacket>().Subscribe(OnRemotePriorityState));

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

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            if (_isEnabled == enabled) return;
            _isEnabled = enabled;
            _mixer.Reset();
            _remoteSample = AxisSample.Neutral;
            _remoteLastSeenUtc = null;
            _lastPriority = SidestickPriority.None;
            _lastLatched = false;
            _lastDualInput = false;
        }

        UpdateAxisCaptureSubscription();
        PublishStatus();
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

        PublishStatus();
    }

    /// <summary>
    /// Sets local Sidestick Priority Takeover Pushbutton pressed/released state (bindable to joystick button or UI).
    /// </summary>
    public void SetLocalPriorityButton(bool pressed)
    {
        lock (_gate) _localPriorityPb = pressed;
        Tick();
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

            _lastPriority = mix.Priority;
            _lastLatched = mix.PriorityLatched;
            _lastDualInput = mix.DualInputActive;
            if (mix.Alert != FbwAudioAlert.None)
                _lastAlert = mix.Alert;
        }

        _sim.TransmitAxis(ElevatorAxisEvent, mix.Pitch16k);
        _sim.TransmitAxis(AileronAxisEvent, mix.Roll16k);
        _sim.TransmitAxis(RudderAxisEvent, mix.Rudder16k);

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
        lock (_gate) _isSupportedAircraft = supported;
        PublishStatus();
    }

    private void OnPeersChanged(ICollection<Peer> peers)
    {
        lock (_gate)
        {
            _hasConnectedPeers = peers.Count > 0;
            if (!_hasConnectedPeers)
            {
                _remoteSample = AxisSample.Neutral;
                _remoteLastSeenUtc = null;
            }
        }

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
        lock (_gate) enabled = _isEnabled;

        if (!enabled)
        {
            _axisCaptureSubs.Disposable = Disposable.Empty;
            return;
        }

        var subs = new CompositeDisposable
        {
            _sim.StreamMaskedAxis(ElevatorAxisEvent).Subscribe(v => { lock (_gate) _localPitch = AxisSample.From16k(v); }),
            _sim.StreamMaskedAxis(AileronAxisEvent).Subscribe(v => { lock (_gate) _localRoll = AxisSample.From16k(v); }),
            _sim.StreamMaskedAxis(RudderAxisEvent).Subscribe(v => { lock (_gate) _localRudder = AxisSample.From16k(v); })
        };

        _axisCaptureSubs.Disposable = subs;
    }

    private void OnRemotePilotInput(FbwPilotInputPacket pkt)
    {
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
            status = new(
                _isSupportedAircraft,
                _isEnabled,
                _localSeat,
                _lastPriority,
                _lastLatched,
                _lastDualInput,
                _lastAlert);
        }

        _status.OnNext(status);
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
