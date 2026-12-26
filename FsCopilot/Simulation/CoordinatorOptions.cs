namespace FsCopilot.Simulation;

public sealed record CoordinatorOptions
{
    public static readonly CoordinatorOptions Default = new();

    public TimeSpan PhysicsSampleInterval { get; init; } = TimeSpan.FromMilliseconds(50);
    public TimeSpan MasterVarSampleInterval { get; init; } = TimeSpan.FromMilliseconds(30);
    public TimeSpan HEventDelay { get; init; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan EchoSuppressTtl { get; init; } = TimeSpan.FromMilliseconds(1500);
    public TimeSpan ReconcileInterval { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ReconcileQuietWindow { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan ReconcileRequestCooldown { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan SnapshotMinInterval { get; init; } = TimeSpan.FromMilliseconds(750);
    public int SnapshotChunkSize { get; init; } = 100;
    public bool EnablePeriodicReconcile { get; init; } = true;
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public IScheduler Scheduler { get; init; } = DefaultScheduler.Instance;
}
