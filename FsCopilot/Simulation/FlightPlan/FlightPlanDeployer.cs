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

    public FlightPlanDeployer(PmdgOptionsManager pmdgOptions, string? plnOutputDirectory = null)
    {
        _pmdgOptions = pmdgOptions;
        _plnOutputDirectory = plnOutputDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FsCopilot",
            "FlightPlans");
    }

    public FlightPlanDeploymentResult Deploy(
        SharedFlightPlanPacket plan,
        ISimClient sim,
        string currentAircraft,
        bool autoLoadNativePln = true)
    {
        var coRoute = SimBriefFetcher.SanitizeCoRoute(plan.CoRouteName);
        var pmdgUpdated = DeployPmdgFiles(plan, coRoute);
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

        return new(pmdgUpdated, savedPln, loadedViaSimConnect);
    }

    public static bool IsNativeMsfsFlightPlanAircraft(string aircraft)
    {
        if (string.IsNullOrWhiteSpace(aircraft)) return false;

        // Avoid calling SimConnect FlightPlanLoad on custom WASM/external-FMC airliners
        var isCustomFmc =
            aircraft.Contains("PMDG", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("FNX", StringComparison.OrdinalIgnoreCase) ||
            aircraft.Contains("Fenix", StringComparison.OrdinalIgnoreCase) ||
            (aircraft.Contains("A350", StringComparison.OrdinalIgnoreCase) &&
             aircraft.Contains("ini", StringComparison.OrdinalIgnoreCase));

        return !isCustomFmc;
    }

    private int DeployPmdgFiles(SharedFlightPlanPacket plan, string coRoute)
    {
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
            Log.Information("[FlightPlan] Deployed PMDG {CoRoute}.rte to {Count} PMDG 777 variant(s)", coRoute, updated);

        return updated;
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
