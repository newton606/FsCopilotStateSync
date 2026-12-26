namespace FsCopilot.Tests;

using System.Collections.Concurrent;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using FsCopilot.Connection;
using FsCopilot.Network;

internal sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _utcNow;

    public FakeTimeProvider(DateTimeOffset? start = null)
    {
        _utcNow = start ?? new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    }

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow += delta;
}

internal sealed class ManualScheduler : IScheduler
{
    private readonly FakeTimeProvider _time;
    private readonly List<ScheduledItem> _queue = [];
    private long _seq;

    public ManualScheduler(FakeTimeProvider time)
    {
        _time = time;
    }

    public DateTimeOffset Now => _time.GetUtcNow();

    public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action) =>
        Schedule(state, TimeSpan.Zero, action);

    public IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action) =>
        Schedule(state, Now + (dueTime < TimeSpan.Zero ? TimeSpan.Zero : dueTime), action);

    public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime, Func<IScheduler, TState, IDisposable> action)
    {
        var disp = new MultipleAssignmentDisposable();
        var item = new ScheduledItem(dueTime, Interlocked.Increment(ref _seq), disp, () =>
        {
            if (disp.IsDisposed) return;
            disp.Disposable = action(this, state);
        });

        lock (_queue)
        {
            _queue.Add(item);
        }

        return disp;
    }

    public void AdvanceBy(TimeSpan delta)
    {
        var target = _time.GetUtcNow() + delta;
        while (true)
        {
            ScheduledItem? next = null;
            lock (_queue)
            {
                var idx = -1;
                for (var i = 0; i < _queue.Count; i++)
                {
                    var candidate = _queue[i];
                    if (candidate.Disposable.IsDisposed)
                    {
                        _queue.RemoveAt(i--);
                        continue;
                    }

                    if (candidate.DueTime > target) continue;

                    if (next is null || candidate.DueTime < next.DueTime ||
                        (candidate.DueTime == next.DueTime && candidate.Seq < next.Seq))
                    {
                        next = candidate;
                        idx = i;
                    }
                }

                if (idx >= 0) _queue.RemoveAt(idx);
            }

            if (next is null) break;

            var jump = next.DueTime - _time.GetUtcNow();
            if (jump > TimeSpan.Zero) _time.Advance(jump);
            next.Invoke();
        }

        var remaining = target - _time.GetUtcNow();
        if (remaining > TimeSpan.Zero) _time.Advance(remaining);
    }

    private sealed record ScheduledItem(DateTimeOffset DueTime, long Seq, MultipleAssignmentDisposable Disposable, Action Invoke);
}

internal sealed class FakeSimClient : ISimClient
{
    private readonly Subject<string> _aircraft = new();
    private readonly Subject<Interact> _interactions = new();
    private readonly ConcurrentDictionary<string, Subject<object>> _varStreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Type, object> _structStreams = new();
    private readonly ConcurrentDictionary<string, object> _clientDataStreams = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Subject<int>> _maskedAxisStreams = new(StringComparer.Ordinal);

    public List<string> ExecutedExpressions { get; } = [];
    public List<(string Name, string? Units, object[] Values)> SetCalls { get; } = [];
    public List<(string EventName, int Value16k)> TransmittedAxes { get; } = [];
    public List<string> LoadedFlightPlans { get; } = [];
    public List<Interact> AppliedInteractions { get; } = [];
    public BehaviorControl Control { get; private set; } = BehaviorControl.Master;

    /// <summary>Optional handler to simulate the sim reacting to RPN execution.</summary>
    public Action<string>? OnExecute { get; set; }

    /// <summary>Optional handler to simulate the sim reacting to direct Set calls.</summary>
    public Action<string, string?, object[]>? OnSet { get; set; }

    public IObservable<string> Aircraft => _aircraft;
    public IObservable<Interact> Interactions => _interactions;

    public IDisposable Register<T>() where T : unmanaged => Disposable.Empty;

    public IObservable<T> Stream<T>() where T : struct =>
        (Subject<T>)_structStreams.GetOrAdd(typeof(T), static _ => new Subject<T>());

    public IObservable<T> StreamClientData<T>(string areaName) where T : struct =>
        (Subject<T>)_clientDataStreams.GetOrAdd($"{areaName}_{typeof(T).FullName}", static _ => new Subject<T>());

    public IObservable<int> StreamMaskedAxis(string eventName) =>
        _maskedAxisStreams.GetOrAdd(eventName, static _ => new Subject<int>());

    public void EmitMaskedAxis(string eventName, int value16k)
    {
        var subj = _maskedAxisStreams.GetOrAdd(eventName, static _ => new Subject<int>());
        subj.OnNext(value16k);
    }

    public void TransmitAxis(string eventName, int value16k) =>
        TransmittedAxes.Add((eventName, value16k));

    public void LoadFlightPlan(string filePath) =>
        LoadedFlightPlans.Add(filePath);

    public void EmitClientData<T>(string areaName, T value) where T : struct
    {
        var subj = (Subject<T>)_clientDataStreams.GetOrAdd($"{areaName}_{typeof(T).FullName}", static _ => new Subject<T>());
        subj.OnNext(value);
    }

    public IObservable<object> Stream(string name, string sUnits) =>
        _varStreams.GetOrAdd(name, static _ => new Subject<object>());

    public void EmitVar(string name, object value)
    {
        var subj = _varStreams.GetOrAdd(name, static _ => new Subject<object>());
        subj.OnNext(value);
    }

    public void EmitAircraft(string name) => _aircraft.OnNext(name);

    public void Set<T>(T def) where T : unmanaged { }

    public void Set(Interact interact) => AppliedInteractions.Add(interact);

    public void Set(string name, string? sUnits, object[] values)
    {
        SetCalls.Add((name, sUnits, values));
        OnSet?.Invoke(name, sUnits, values);
    }

    public void SetControl(BehaviorControl value) => Control = value;

    public void Execute(string expression)
    {
        ExecutedExpressions.Add(expression);
        OnExecute?.Invoke(expression);
    }
}

/// <summary>
/// In-memory 2-peer network that encodes and decodes every packet using its real IPacketCodec,
/// verifying both binary framing and Coordinator message flows.
/// </summary>
internal sealed class InMemoryNetworkBus
{
    public InMemoryNetworkEndpoint MasterNet { get; }
    public InMemoryNetworkEndpoint SlaveNet { get; }

    public bool IsConnected { get; private set; } = true;
    public bool DropUnreliable { get; set; }

    public InMemoryNetworkBus(bool startConnected = true)
    {
        IsConnected = startConnected;
        MasterNet = new(this, "MASTER");
        SlaveNet = new(this, "SLAVE");
    }

    public void SetRoutingEnabled(bool enabled) => IsConnected = enabled;

    public void ConnectBoth()
    {
        IsConnected = true;
        MasterNet.SetPeers([new Peer("SLAVE", "SlavePilot", 10, Peer.TransportKind.Direct)]);
        SlaveNet.SetPeers([new Peer("MASTER", "MasterPilot", 10, Peer.TransportKind.Direct)]);
    }

    public void DisconnectBoth()
    {
        IsConnected = false;
        MasterNet.SetPeers([]);
        SlaveNet.SetPeers([]);
    }

    internal void Route(InMemoryNetworkEndpoint sender, Type packetType, byte[] encoded, bool unreliable)
    {
        if (!IsConnected) return;
        if (unreliable && DropUnreliable) return;
        var target = ReferenceEquals(sender, MasterNet) ? SlaveNet : MasterNet;
        target.Deliver(packetType, encoded);
    }
}

internal sealed class InMemoryNetworkEndpoint : INetwork
{
    private readonly InMemoryNetworkBus _bus;
    private readonly string _peerId;
    private readonly BehaviorSubject<ICollection<Peer>> _peers = new([]);
    private readonly ConcurrentDictionary<Type, object> _streams = new();
    private readonly ConcurrentDictionary<Type, (Action<object, BinaryWriter> Encode, Func<BinaryReader, object> Decode)> _codecs = new();

    public List<object> SentPackets { get; } = [];

    public InMemoryNetworkEndpoint(InMemoryNetworkBus bus, string peerId)
    {
        _bus = bus;
        _peerId = peerId;
    }

    public IObservable<ICollection<Peer>> Peers => _peers;

    public void SetPeers(ICollection<Peer> peers) => _peers.OnNext(peers);

    public Task<ConnectionResult> Connect(string target, CancellationToken ct) =>
        Task.FromResult(ConnectionResult.Success);

    public void Disconnect() => _peers.OnNext([]);

    public void RegisterPacket<TPacket, TCodec>()
        where TPacket : notnull
        where TCodec : IPacketCodec<TPacket>, new()
    {
        var codec = new TCodec();
        _codecs[typeof(TPacket)] = (
            (obj, bw) => codec.Encode((TPacket)obj, bw),
            br => codec.Decode(br)!
        );
    }

    public void SendAll<TPacket>(TPacket packet, bool unreliable = false) where TPacket : notnull
    {
        SentPackets.Add(packet);
        if (!_codecs.TryGetValue(typeof(TPacket), out var pair)) return;

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            pair.Encode(packet, bw);

        _bus.Route(this, typeof(TPacket), ms.ToArray(), unreliable);
    }

    public IObservable<TPacket> Stream<TPacket>() =>
        (Subject<TPacket>)_streams.GetOrAdd(typeof(TPacket), static _ => new Subject<TPacket>());

    internal void Deliver(Type packetType, byte[] encoded)
    {
        if (!_codecs.TryGetValue(packetType, out var pair)) return;
        if (!_streams.TryGetValue(packetType, out var subj)) return;

        using var ms = new MemoryStream(encoded);
        using var br = new BinaryReader(ms, System.Text.Encoding.UTF8);
        var decoded = pair.Decode(br);

        subj.GetType().GetMethod("OnNext")!.Invoke(subj, [decoded]);
    }
}
