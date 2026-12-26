namespace FsCopilot.Simulation.Gsx;

public enum GsxService : byte
{
    Deboarding = 1,
    Catering = 2,
    Refueling = 3,
    Boarding = 4,
    Pushback = 5,
    Jetways = 6,
    Stairs = 7,
    Gpu = 8,
    Deicing = 9,
    FollowMe = 10,
    Cleaning = 11,
    Water = 12,
    Lavatory = 13
}

/// <summary>
/// Official FSDreamTeam Couatl service state values reported in L:FSDT_GSX_*_STATE.
/// </summary>
public enum GsxServiceState : int
{
    Unknown = 0,
    Callable = 1,
    NotAvailable = 2,
    Bypassed = 3,
    Requested = 4,
    Performing = 5,
    Completed = 6
}

public sealed record GsxServiceDefinition(
    GsxService Service,
    string StateLVar,
    int? MainMenuChoice,
    bool IsPushback = false);

public static class GsxVars
{
    public const string CouatlStarted = "L:FSDT_GSX_COUATL_STARTED";
    public const string VersionMajor = "L:FSDT_GSX_VERSION_MAJOR";
    public const string VersionMinor = "L:FSDT_GSX_VERSION_MINOR";
    public const string VersionBuild = "L:FSDT_GSX_VERSION_BUILD";

    public const string MenuOpen = "L:FSDT_GSX_MENU_OPEN";
    public const string MenuChoice = "L:FSDT_GSX_MENU_CHOICE";

    // Slave conflict-guard LVars (disabled on Slave while GSX sync is active so Master remains authoritative)
    public const string AutomationFuel = "L:FSDT_GSX_AUTOMATION_FUEL";
    public const string AutomationPayload = "L:FSDT_GSX_AUTOMATION_PAYLOAD";
    public const string AutomationDoors = "L:FSDT_GSX_AUTOMATION_DOORS";
    public const string SettingsProgressRefuel = "L:FSDT_GSX_SETTINGS_PROGRESS_REFUEL";
    public const string SettingsPushbackFullFreeze = "L:FSDT_GSX_SETTINGS_PUSHBACK_FULLFREEZE";

    public static readonly string[] SlaveConflictGuardVars =
    [
        AutomationFuel,
        AutomationPayload,
        AutomationDoors,
        SettingsProgressRefuel,
        SettingsPushbackFullFreeze
    ];

    // Safe Category B writable control/config LVars synced Master -> Slave with pre-apply checks
    public static readonly string[] SafeControlVars =
    [
        "L:FSDT_GSX_SetGate_Name",
        "L:FSDT_GSX_SetGate_Number",
        "L:FSDT_GSX_SetGate_Suffix",
        "L:FSDT_GSX_NUMPASSENGERS_TOTAL",
        "L:FSDT_GSX_NUMCREW",
        "L:FSDT_GSX_NUMPILOTS",
        "L:FSDT_GSX_ENGINE_START_CONFIRMED",
        "L:FSDT_GSX_BYPASS_PIN",
        "L:FSDT_GSX_START_BEFORE_PUSH",
        "L:FSDT_GSX_DEICING_TYPE",
        "L:FSDT_GSX_DEICING_CONCENTRATION"
    ];

    public static readonly GsxServiceDefinition[] Services =
    [
        new(GsxService.Deboarding, "L:FSDT_GSX_DEBOARDING_STATE", MainMenuChoice: 0),
        new(GsxService.Catering, "L:FSDT_GSX_CATERING_STATE", MainMenuChoice: 1),
        new(GsxService.Refueling, "L:FSDT_GSX_REFUELING_STATE", MainMenuChoice: 2),
        new(GsxService.Boarding, "L:FSDT_GSX_BOARDING_STATE", MainMenuChoice: 3),
        new(GsxService.Pushback, "L:FSDT_GSX_DEPARTURE_STATE", MainMenuChoice: 4, IsPushback: true),
        new(GsxService.Jetways, "L:FSDT_GSX_OPERATEJETWAYS_STATE", MainMenuChoice: 5),
        new(GsxService.Stairs, "L:FSDT_GSX_OPERATESTAIRS_STATE", MainMenuChoice: 6),
        new(GsxService.Gpu, "L:FSDT_GSX_GPU_STATE", MainMenuChoice: 7),
        new(GsxService.Deicing, "L:FSDT_GSX_DEICING_STATE", MainMenuChoice: 8),
        new(GsxService.FollowMe, "L:FSDT_GSX_FOLLOWME_STATE", MainMenuChoice: null),
        new(GsxService.Cleaning, "L:FSDT_GSX_CLEANING_STATE", MainMenuChoice: null),
        new(GsxService.Water, "L:FSDT_GSX_WATER_STATE", MainMenuChoice: null),
        new(GsxService.Lavatory, "L:FSDT_GSX_LAVATORY_STATE", MainMenuChoice: null)
    ];

    public static readonly IReadOnlyDictionary<GsxService, GsxServiceDefinition> ServiceById =
        Services.ToDictionary(s => s.Service);
}

public sealed record GsxSyncOptions
{
    public static readonly GsxSyncOptions Default = new();

    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Pushback is disabled on Slave by default because Master's Physics stream already drives
    /// Slave's position while WASM holds SimConnect freeze; Couatl pushback freeze can fight it.
    /// </summary>
    public bool AllowSlavePushback { get; init; } = false;

    /// <summary>
    /// Delay after writing 1 (>L:FSDT_GSX_MENU_OPEN) before sending the choice index.
    /// </summary>
    public TimeSpan MenuOpenDelay { get; init; } = TimeSpan.FromMilliseconds(350);

    /// <summary>
    /// Minimum spacing between consecutive GSX menu actions queued on Slave.
    /// </summary>
    public TimeSpan CommandSpacing { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Correlation window on Master: if a service transitions to Requested shortly after
    /// a raw L:FSDT_GSX_MENU_CHOICE was already forwarded, suppress duplicate service trigger.
    /// </summary>
    public TimeSpan MenuToServiceCorrelationWindow { get; init; } = TimeSpan.FromMilliseconds(1500);

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
    public IScheduler Scheduler { get; init; } = DefaultScheduler.Instance;
}

public sealed record GsxStatus(
    bool LocalAvailable,
    string LocalVersion,
    bool RemoteAvailable,
    string RemoteVersion,
    bool IsActive,
    bool VersionMismatch,
    bool RequiresVersionApproval,
    bool VersionMismatchAccepted,
    string? LastAction)
{
    public static readonly GsxStatus Initial = new(false, string.Empty, false, string.Empty, false, false, false, false, null);
}
