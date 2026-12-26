namespace FsCopilot.Simulation.FlightPlan;

using Connection;
using Pmdg;

/// <summary>
/// Deploys synced SimBrief flight plan files locally:
///   - PMDG 777: saves {CoRoute}.rte to work\Flightplans\ and {Origin}{Dest}.wx to work\WX\
///   - MSFS Native / Working Title: saves {CoRoute}.pln and optionally invokes SimConnect FlightPlanLoad
/// </summary>
public sealed class FlightPlanDeployer
{
    private readonly PmdgOptionsManager _pmdgOptions;
    private readonly string _plnOutputDirectory;
    private readonly IReadOnlyList<string> _wasmRoots;

    public FlightPlanDeployer(
        PmdgOptionsManager pmdgOptions,
        string? plnOutputDirectory = null,
        IEnumerable<string>? wasmRoots = null)
    {
        _pmdgOptions = pmdgOptions;
        _plnOutputDirectory = plnOutputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FsCopilot",
            "FlightPlans");
        _wasmRoots = wasmRoots is not null
            ? wasmRoots.ToArray()
            : PmdgOptionsManager.GetDefaultSearchRoots();
    }

    public FlightPlanDeploymentResult Deploy(
        SharedFlightPlanPacket plan,
        ISimClient sim,
        string currentAircraft,
        bool autoLoadNativePln = true)
    {
        var coRoute = SimBriefFetcher.SanitizeCoRoute(plan.CoRouteName);

        var isPmdg = string.IsNullOrWhiteSpace(currentAircraft) || IsPmdgAircraft(currentAircraft);
        var isA350 = IsIniA350Aircraft(currentAircraft);

        var pmdgUpdated = 0;
        var pmdgRteWritten = false;
        if (isPmdg)
            pmdgUpdated = DeployPmdgFiles(plan, coRoute, out pmdgRteWritten);

        var iniA350Written = false;
        if (isA350)
            iniA350Written = DeployIniA350File(plan, coRoute);

        var savedPln = SaveMsfsPln(plan, coRoute);

        var loadedViaSimConnect = false;
        if (autoLoadNativePln && !string.IsNullOrWhiteSpace(savedPln) && IsNativeMsfsFlightPlanAircraft(currentAircraft))
        {
            // SimConnect FlightPlanLoad accepts path without extension (or full path)
            var pathNoExt = Path.ChangeExtension(savedPln, null);
            if (!string.IsNullOrWhiteSpace(pathNoExt))
            {
                sim.LoadFlightPlan(pathNoExt);
                loadedViaSimConnect = true;
                Log.Information("[FlightPlan] Loaded native MSFS flight plan via SimConnect: {Path}", pathNoExt);
            }
        }

        return new(pmdgUpdated, savedPln, loadedViaSimConnect, pmdgRteWritten, iniA350Written);
    }

    public static bool IsPmdgAircraft(string aircraft) =>
        !string.IsNullOrWhiteSpace(aircraft) &&
        aircraft.Contains("PMDG", StringComparison.OrdinalIgnoreCase);

    public static bool IsIniA350Aircraft(string aircraft) =>
        !string.IsNullOrWhiteSpace(aircraft) &&
        (aircraft.Equals("A350", StringComparison.OrdinalIgnoreCase) ||
         aircraft.Contains("A350", StringComparison.OrdinalIgnoreCase));

    public static bool IsNativeMsfsFlightPlanAircraft(string aircraft)
    {
        if (string.IsNullOrWhiteSpace(aircraft)) return false;

        // Avoid calling SimConnect FlightPlanLoad on custom WASM/external-FMC airliners
        var isCustomFmc =
            aircraft.Contains("PMDG", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("FNX", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("Fenix", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("A350", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("A340", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("A380", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("FSLabs", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("MD-11", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("MD11", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("iFly", StringComparison.OrdinalIgnoreCase);

        return !isCustomFmc;
    }

    private int DeployPmdgFiles(SharedFlightPlanPacket plan, string coRoute, out bool rteWritten)
    {
        rteWritten = false;
        if (string.IsNullOrWhiteSpace(plan.PmdgRteContent) && string.IsNullOrWhiteSpace(plan.PmdgWxContent))
            return 0;

        var optionFiles = _pmdgOptions.DiscoverOptionFiles();
        var updated = 0;
        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        foreach (var iniPath in optionFiles)
        {
            var workDir = Path.GetDirectoryName(iniPath);
            if (string.IsNullOrWhiteSpace(workDir)) continue;

            try
            {
                var wroteAny = false;
                if (!string.IsNullOrWhiteSpace(plan.PmdgRteContent))
                {
                    var fpDir = Path.Combine(workDir, "Flightplans");
                    Directory.CreateDirectory(fpDir);
                    var rtePath = Path.Combine(fpDir, $"{coRoute}.rte");
                    File.WriteAllText(rtePath, plan.PmdgRteContent, utf8NoBom);
                    rteWritten = true;
                    wroteAny = true;
                }

                if (!string.IsNullOrWhiteSpace(plan.PmdgWxContent))
                {
                    var wxName = SimBriefFetcher.SanitizeCoRoute($"{plan.OriginIcao}{plan.DestinationIcao}");
                    var wxDir = Path.Combine(workDir, "WX");
                    Directory.CreateDirectory(wxDir);
                    var wxPath = Path.Combine(wxDir, $"{wxName}.wx");
                    File.WriteAllText(wxPath, plan.PmdgWxContent, utf8NoBom);
                    wroteAny = true;
                }

                if (wroteAny) updated++;
            }
            catch (Exception e)
            {
                Log.Warning(e, "[FlightPlan] Failed to write PMDG route files into {WorkDir}", workDir);
            }
        }

        if (updated > 0)
        {
            Log.Information("[FlightPlan] Deployed PMDG {Kind} ({CoRoute}) to {Count} PMDG 777 variant(s)",
                rteWritten ? ".rte/.wx" : ".wx", coRoute, updated);
        }

        return updated;
    }

    private bool DeployIniA350File(SharedFlightPlanPacket plan, string coRoute)
    {
        if (string.IsNullOrWhiteSpace(plan.IniA350FplContent))
            return false;

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var wrote = false;

        foreach (var root in _wasmRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            var a350Work = Path.Combine(root, "inibuilds-aircraft-a350", "work");
            if (!Directory.Exists(a350Work)) continue;

            try
            {
                var fpDir = Path.Combine(a350Work, "flightplans");
                Directory.CreateDirectory(fpDir);
                var fplPath = Path.Combine(fpDir, $"{coRoute}_INA.fpl");
                File.WriteAllText(fplPath, plan.IniA350FplContent, utf8NoBom);
                wrote = true;
                Log.Information("[FlightPlan] Deployed iniBuilds A350 route to {Path}", fplPath);
            }
            catch (Exception e)
            {
                Log.Warning(e, "[FlightPlan] Failed to write iniBuilds A350 .fpl into {WorkDir}", a350Work);
            }
        }

        return wrote;
    }

    private string? SaveMsfsPln(SharedFlightPlanPacket plan, string coRoute)
    {
        if (string.IsNullOrWhiteSpace(plan.MsfsPlnContent)) return null;

        try
        {
            Directory.CreateDirectory(_plnOutputDirectory);
            var plnPath = Path.Combine(_plnOutputDirectory, $"{coRoute}.pln");
            File.WriteAllText(plnPath, plan.MsfsPlnContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return plnPath;
        }
        catch (Exception e)
        {
            Log.Warning(e, "[FlightPlan] Failed to save MSFS .pln file to {Dir}", _plnOutputDirectory);
            return null;
        }
    }
}
