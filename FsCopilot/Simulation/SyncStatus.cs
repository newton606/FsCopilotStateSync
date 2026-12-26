namespace FsCopilot.Simulation;

public sealed record SyncStatus(
    string ProfileName,
    int TrackedVariables,
    int PendingVerifications,
    int FailedConvergences,
    bool IsInSync,
    DateTimeOffset? LastSyncedUtc)
{
    public static readonly SyncStatus Empty = new(string.Empty, 0, 0, 0, true, null);
}
