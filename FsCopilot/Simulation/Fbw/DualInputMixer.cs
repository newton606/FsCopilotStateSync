namespace FsCopilot.Simulation.Fbw;

public enum PilotSeat : byte
{
    Captain = 0,
    FirstOfficer = 1
}

public enum SidestickPriority : byte
{
    None = 0,
    Captain = 1,
    FirstOfficer = 2
}

public enum FbwAudioAlert : byte
{
    None = 0,
    DualInput = 1,
    PriorityLeft = 2,
    PriorityRight = 3
}

public readonly record struct AxisSample(
    double Pitch,
    double Roll,
    double Rudder,
    bool PriorityButtonDown)
{
    public static readonly AxisSample Neutral = new(0.0, 0.0, 0.0, false);

    public static double From16k(int value16k) => Math.Clamp(value16k / 16383.0, -1.0, 1.0);
    public static int To16k(double normalized) => (int)Math.Round(Math.Clamp(normalized, -1.0, 1.0) * 16383.0);
}

public sealed record FbwDualInputOptions
{
    public static readonly FbwDualInputOptions Default = new();

    /// <summary>Deadzone applied to each sidestick/pedal axis so resting hardware jitter doesn't trigger Dual Input.</summary>
    public double Deadzone { get; init; } = 0.05;

    /// <summary>Real Airbus priority latch duration (holding Takeover PB >= 40 s latches exclusive priority).</summary>
    public TimeSpan LatchDuration { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>Failsafe: zero remote pilot axes if no packet arrives within this window.</summary>
    public TimeSpan RemoteInputTimeout { get; init; } = TimeSpan.FromMilliseconds(300);

    /// <summary>Repeat interval for the "DUAL INPUT" alert while both sidesticks are deflected.</summary>
    public TimeSpan DualInputCalloutInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Input stream send interval (default 25 ms = 40 Hz).</summary>
    public TimeSpan SendInterval { get; init; } = TimeSpan.FromMilliseconds(25);

    /// <summary>When true, latching Priority as the non-host pilot automatically hands over flight-physics hosting for 0 ms feel.</summary>
    public bool AutoTransferPhysicsOnPriorityLatch { get; init; } = true;

    public Func<string, bool> AircraftMatcher { get; init; } = name =>
        name.Contains("A319", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A320", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A321", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A330", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A340", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A350", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("A380", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("FNX", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("Fenix", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("FBW", StringComparison.OrdinalIgnoreCase);

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public IScheduler Scheduler { get; init; } = DefaultScheduler.Instance;
}

public readonly record struct DualInputMixResult(
    double EffectivePitch,
    double EffectiveRoll,
    double EffectiveRudder,
    SidestickPriority Priority,
    bool PriorityLatched,
    bool DualInputActive,
    bool RemoteTimedOut,
    FbwAudioAlert Alert)
{
    public int Pitch16k => AxisSample.To16k(EffectivePitch);
    public int Roll16k => AxisSample.To16k(EffectiveRoll);
    public int Rudder16k => AxisSample.To16k(EffectiveRudder);
}

/// <summary>
/// Pure, deterministic Airbus FBW Dual-Input &amp; Sidestick Priority state machine:
///   - Algebraic summing + clamping [-1, +1] in normal Dual-Input mode
///   - Configurable deadzone with smooth rescaling
///   - "DUAL INPUT" alert when both sticks are deflected simultaneously
///   - Sidestick Priority Takeover PB ("PRIORITY LEFT" / "PRIORITY RIGHT"), last-pressed wins, 40 s latch
///   - 300 ms remote input timeout failsafe (prevents stuck deflection on disconnect/lag)
/// </summary>
public sealed class DualInputMixer
{
    private readonly FbwDualInputOptions _options;
    private readonly TimeProvider _time;

    private SidestickPriority _priority = SidestickPriority.None;
    private bool _priorityLatched;
    private bool _prevCptPb;
    private bool _prevFoPb;
    private DateTimeOffset? _priorityHoldStartUtc;
    private DateTimeOffset _lastDualInputAlertUtc = DateTimeOffset.MinValue;

    public SidestickPriority Priority => _priority;
    public bool PriorityLatched => _priorityLatched;

    public DualInputMixer(FbwDualInputOptions? options = null)
    {
        _options = options ?? FbwDualInputOptions.Default;
        _time = _options.TimeProvider;
    }

    public void Reset()
    {
        _priority = SidestickPriority.None;
        _priorityLatched = false;
        _prevCptPb = false;
        _prevFoPb = false;
        _priorityHoldStartUtc = null;
        _lastDualInputAlertUtc = DateTimeOffset.MinValue;
    }

    public DualInputMixResult Mix(
        AxisSample captainRaw,
        AxisSample foRaw,
        DateTimeOffset? remoteLastSeenUtc,
        PilotSeat remoteSeat)
    {
        var now = _time.GetUtcNow();
        var remoteTimedOut = !remoteLastSeenUtc.HasValue ||
                             now - remoteLastSeenUtc.Value > _options.RemoteInputTimeout;

        if (remoteTimedOut)
        {
            if (remoteSeat == PilotSeat.FirstOfficer) foRaw = AxisSample.Neutral;
            else captainRaw = AxisSample.Neutral;

            // Release remote priority on disconnect/timeout so control returns cleanly to local pilot
            var remotePriority = remoteSeat == PilotSeat.FirstOfficer
                ? SidestickPriority.FirstOfficer
                : SidestickPriority.Captain;
            if (_priority == remotePriority)
            {
                _priority = SidestickPriority.None;
                _priorityLatched = false;
                _priorityHoldStartUtc = null;
            }
        }

        var alert = UpdatePriorityLogic(captainRaw.PriorityButtonDown, foRaw.PriorityButtonDown, now);

        var cptPitch = ApplyDeadzone(captainRaw.Pitch, _options.Deadzone);
        var cptRoll = ApplyDeadzone(captainRaw.Roll, _options.Deadzone);
        var cptRudder = ApplyDeadzone(captainRaw.Rudder, _options.Deadzone);

        var foPitch = ApplyDeadzone(foRaw.Pitch, _options.Deadzone);
        var foRoll = ApplyDeadzone(foRaw.Roll, _options.Deadzone);
        var foRudder = ApplyDeadzone(foRaw.Rudder, _options.Deadzone);

        var cptDeflected = Math.Abs(cptPitch) > 0.0 || Math.Abs(cptRoll) > 0.0;
        var foDeflected = Math.Abs(foPitch) > 0.0 || Math.Abs(foRoll) > 0.0;

        double effPitch;
        double effRoll;
        double effRudder;
        var dualInput = false;

        switch (_priority)
        {
            case SidestickPriority.Captain:
                effPitch = cptPitch;
                effRoll = cptRoll;
                effRudder = cptRudder;
                break;

            case SidestickPriority.FirstOfficer:
                effPitch = foPitch;
                effRoll = foRoll;
                effRudder = foRudder;
                break;

            default:
                effPitch = Math.Clamp(cptPitch + foPitch, -1.0, 1.0);
                effRoll = Math.Clamp(cptRoll + foRoll, -1.0, 1.0);
                effRudder = Math.Clamp(cptRudder + foRudder, -1.0, 1.0);
                dualInput = cptDeflected && foDeflected;
                break;
        }

        if (dualInput && alert == FbwAudioAlert.None)
        {
            if (now - _lastDualInputAlertUtc >= _options.DualInputCalloutInterval)
            {
                _lastDualInputAlertUtc = now;
                alert = FbwAudioAlert.DualInput;
            }
        }
        else if (!dualInput)
        {
            // Reset repeat timer when sticks return out of dual input so the next conflict alerts immediately
            _lastDualInputAlertUtc = DateTimeOffset.MinValue;
        }

        return new(effPitch, effRoll, effRudder, _priority, _priorityLatched, dualInput, remoteTimedOut, alert);
    }

    private FbwAudioAlert UpdatePriorityLogic(bool cptPb, bool foPb, DateTimeOffset now)
    {
        var alert = FbwAudioAlert.None;
        var cptRising = cptPb && !_prevCptPb;
        var foRising = foPb && !_prevFoPb;

        // Rising edge: last-pressed wins; pressing the already-latched pilot's PB unlatches back to Dual Input
        if (cptRising)
        {
            if (_priorityLatched && _priority == SidestickPriority.Captain)
            {
                _priority = SidestickPriority.None;
                _priorityLatched = false;
                _priorityHoldStartUtc = null;
            }
            else
            {
                _priority = SidestickPriority.Captain;
                _priorityLatched = false;
                _priorityHoldStartUtc = now;
                alert = FbwAudioAlert.PriorityLeft;
            }
        }
        else if (foRising)
        {
            if (_priorityLatched && _priority == SidestickPriority.FirstOfficer)
            {
                _priority = SidestickPriority.None;
                _priorityLatched = false;
                _priorityHoldStartUtc = null;
            }
            else
            {
                _priority = SidestickPriority.FirstOfficer;
                _priorityLatched = false;
                _priorityHoldStartUtc = now;
                alert = FbwAudioAlert.PriorityRight;
            }
        }

        // Check 40-second latch while active pilot keeps Priority PB held
        var activePbHeld = (_priority == SidestickPriority.Captain && cptPb) ||
                           (_priority == SidestickPriority.FirstOfficer && foPb);

        if (_priority != SidestickPriority.None && !_priorityLatched)
        {
            if (activePbHeld)
            {
                _priorityHoldStartUtc ??= now;
                if (now - _priorityHoldStartUtc.Value >= _options.LatchDuration)
                    _priorityLatched = true;
            }
            else
            {
                // Released before latch duration -> return to Dual Input
                _priority = SidestickPriority.None;
                _priorityHoldStartUtc = null;
            }
        }

        _prevCptPb = cptPb;
        _prevFoPb = foPb;
        return alert;
    }

    public static double ApplyDeadzone(double value, double deadzone)
    {
        var clamped = Math.Clamp(value, -1.0, 1.0);
        var abs = Math.Abs(clamped);
        if (abs <= deadzone) return 0.0;
        if (deadzone >= 1.0) return 0.0;

        var scaled = (abs - deadzone) / (1.0 - deadzone);
        return Math.Sign(clamped) * scaled;
    }
}
