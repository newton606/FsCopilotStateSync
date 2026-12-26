namespace FsCopilot.Simulation.FlightPlan;

using System.Globalization;
using System.Text.Json;

public interface ISimBriefFetcher
{
    Task<SharedFlightPlanPacket?> FetchAsync(string userOrPilotId, CancellationToken ct);
}

public sealed record SimBriefFileLinks(string? PmdgRteUrl, string? PmdgWxUrl, string? MsfsPlnUrl, string? IniA350FplUrl = null);

/// <summary>
/// Fetches the latest active SimBrief OFP JSON plus PMDG .rte/.wx and MSFS .pln downloads
/// using SimBrief's public read-only XML/JSON fetcher endpoint (no API key or login required).
/// </summary>
public sealed class SimBriefFetcher : ISimBriefFetcher, IDisposable
{
    private const int MaxDownloadedFileBytes = 256 * 1024;
    private const double LbsToKg = 0.45359237;

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public SimBriefFetcher(HttpClient? http = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
    }

    public void Dispose()
    {
        if (_ownsHttp) _http.Dispose();
    }

    public async Task<SharedFlightPlanPacket?> FetchAsync(string userOrPilotId, CancellationToken ct)
    {
        var trimmed = userOrPilotId.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return null;

        var queryParam = trimmed.All(char.IsDigit) ? "userid" : "username";
        var url = $"https://www.simbrief.com/api/xml.fetcher.php?{queryParam}={Uri.EscapeDataString(trimmed)}&json=1";

        string json;
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log.Warning("[SimBrief] Fetch failed with HTTP {Status} for {User}", resp.StatusCode, trimmed);
                return null;
            }

            json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            Log.Warning(e, "[SimBrief] Failed to fetch OFP for {User}", trimmed);
            return null;
        }

        var parsed = ParseOfpJson(json, trimmed, out var links);
        if (parsed is null) return null;

        // Download PMDG .rte, .wx, MSFS .pln, and iniBuilds A350 .fpl payloads concurrently
        var rteTask = DownloadOptionalTextAsync(links.PmdgRteUrl, ct);
        var wxTask = DownloadOptionalTextAsync(links.PmdgWxUrl, ct);
        var plnTask = DownloadOptionalTextAsync(links.MsfsPlnUrl, ct);
        var a350Task = DownloadOptionalTextAsync(links.IniA350FplUrl, ct);

        await Task.WhenAll(rteTask, wxTask, plnTask, a350Task).ConfigureAwait(false);

        return parsed with
        {
            PmdgRteContent = rteTask.Result,
            PmdgWxContent = wxTask.Result,
            MsfsPlnContent = plnTask.Result,
            IniA350FplContent = a350Task.Result
        };
    }

    public static SharedFlightPlanPacket? ParseOfpJson(string json, string simBriefUser, out SimBriefFileLinks links)
    {
        links = new(null, null, null);
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var origin = GetNestedString(root, "origin", "icao_code");
            var dest = GetNestedString(root, "destination", "icao_code");
            if (string.IsNullOrWhiteSpace(origin) || string.IsNullOrWhiteSpace(dest))
                return null;

            var alt = GetNestedString(root, "alternate", "icao_code");
            var callsign = GetNestedString(root, "atc", "callsign");
            var aircraft = GetNestedString(root, "aircraft", "icaocode");
            var route = GetNestedString(root, "general", "route");
            var ofpId = GetNestedString(root, "params", "request_id");
            if (string.IsNullOrEmpty(ofpId))
                ofpId = GetNestedString(root, "params", "time_generated");

            var units = GetNestedString(root, "params", "units");
            var isLbs = string.Equals(units, "lbs", StringComparison.OrdinalIgnoreCase);

            var cruiseAlt = GetNestedInt(root, "general", "initial_altitude");
            var costIndex = GetNestedInt(root, "general", "costindex");
            var rawFuel = GetNestedInt(root, "fuel", "plan_ramp");
            var rawZfw = GetNestedInt(root, "weights", "est_zfw");
            var pax = GetNestedInt(root, "weights", "pax_count");

            var fuelKg = isLbs ? (int)Math.Round(rawFuel * LbsToKg) : rawFuel;
            var zfwKg = isLbs ? (int)Math.Round(rawZfw * LbsToKg) : rawZfw;

            // Use standard 8-char CO RTE name (e.g. EDDSEDSB) matching PMDG 777 ROUTES convention
            var coRoute = SanitizeCoRoute($"{origin}{dest}");

            // Extract download URLs from `files.directory` + `fms_downloads.<key>.link`
            // SimBrief uses `pmr` for PMDG Flightplan (.rte), `pmw` for PMDG Wind Uplink (.wx),
            // `ina` for iniBuilds A350 (.fpl), and `m24`/`mfs` for MSFS (.pln).
            var baseDir = GetNestedString(root, "files", "directory");
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                if (!baseDir.EndsWith('/')) baseDir += "/";
                var pmdLink = GetDownloadLink(root, "pmr") ?? GetDownloadLink(root, "pmd");
                var pmwLink = GetDownloadLink(root, "pmw");
                var mfsLink = GetDownloadLink(root, "m24") ?? GetDownloadLink(root, "mfs") ?? GetDownloadLink(root, "fs2020");
                var inaLink = GetDownloadLink(root, "ina") ?? GetDownloadLink(root, "inb");

                links = new(
                    CombineUrl(baseDir, pmdLink),
                    CombineUrl(baseDir, pmwLink),
                    CombineUrl(baseDir, mfsLink),
                    CombineUrl(baseDir, inaLink));
            }

            return new SharedFlightPlanPacket(
                OfpId: ofpId,
                SimBriefUser: simBriefUser,
                Callsign: callsign,
                OriginIcao: origin.ToUpperInvariant(),
                DestinationIcao: dest.ToUpperInvariant(),
                AlternateIcao: alt.ToUpperInvariant(),
                AircraftIcao: aircraft.ToUpperInvariant(),
                Route: route,
                CruiseAltitudeFt: cruiseAlt,
                CostIndex: costIndex,
                BlockFuelKg: fuelKg,
                ZeroFuelWeightKg: zfwKg,
                PassengerCount: pax,
                CoRouteName: coRoute,
                PmdgRteContent: null,
                PmdgWxContent: null,
                MsfsPlnContent: null);
        }
        catch (Exception e)
        {
            Log.Warning(e, "[SimBrief] Failed to parse OFP JSON");
            return null;
        }
    }

    private async Task<string?> DownloadOptionalTextAsync(string? url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        try
        {
            using var resp = await _http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;

            var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > MaxDownloadedFileBytes) return null;

            return Encoding.UTF8.GetString(bytes);
        }
        catch (Exception e)
        {
            Log.Debug(e, "[SimBrief] Optional file download skipped: {Url}", url);
            return null;
        }
    }

    public static string SanitizeCoRoute(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-')
                sb.Append(char.ToUpperInvariant(ch));
        }

        return sb.Length > 0 ? sb.ToString() : "FSCOPILOT01";
    }

    private static string? GetDownloadLink(JsonElement root, string key)
    {
        if (!root.TryGetProperty("fms_downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object)
            return null;
        if (!downloads.TryGetProperty(key, out var item) || item.ValueKind != JsonValueKind.Object)
            return null;
        if (!item.TryGetProperty("link", out var link) || link.ValueKind != JsonValueKind.String)
            return null;
        var s = link.GetString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string? CombineUrl(string baseDir, string? relative) =>
        string.IsNullOrWhiteSpace(relative)
            ? null
            : relative.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? relative
                : baseDir + relative.TrimStart('/');

    private static string GetNestedString(JsonElement root, string section, string key)
    {
        if (!root.TryGetProperty(section, out var sec) || sec.ValueKind != JsonValueKind.Object)
            return string.Empty;
        if (!sec.TryGetProperty(key, out var prop))
            return string.Empty;
        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            _ => string.Empty
        };
    }

    private static int GetNestedInt(JsonElement root, string section, string key)
    {
        var s = GetNestedString(root, section, key);
        if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
            return i;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            return (int)Math.Round(d);
        return 0;
    }
}
