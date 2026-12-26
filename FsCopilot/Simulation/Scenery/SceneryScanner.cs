namespace FsCopilot.Simulation.Scenery;

using System.Text.Json;
using System.Text.RegularExpressions;

public sealed record AirportSceneryEntry(
    string Icao,
    string PackageFolder,
    string Title,
    string Creator,
    string Version,
    string Source)
{
    public bool IsDefault => string.Equals(Source, "Default", StringComparison.OrdinalIgnoreCase);

    public string DisplayName => IsDefault
        ? "Default MSFS"
        : string.IsNullOrWhiteSpace(Version)
            ? (string.IsNullOrWhiteSpace(Title) ? PackageFolder : Title)
            : $"{(string.IsNullOrWhiteSpace(Title) ? PackageFolder : Title)} (v{Version})";

    public static AirportSceneryEntry DefaultFor(string icao) =>
        new(icao.ToUpperInvariant(), string.Empty, "Default MSFS", "Asobo/Default", string.Empty, "Default");
}

public interface ISceneryScanner
{
    AirportSceneryEntry[] ScanAirports(IEnumerable<string> icaos);
}

/// <summary>
/// Scans installed MSFS 2020 &amp; MSFS 2024 Community, Official, and StreamedPackages folders
/// for airport scenery addons matching specific ICAO codes (e.g. departure &amp; arrival).
/// </summary>
public sealed class SceneryScanner : ISceneryScanner
{
    private readonly IReadOnlyList<(string Root, string Source)> _scanDirs;

    public SceneryScanner()
        : this(GetDefaultScanDirectories())
    {
    }

    public SceneryScanner(IEnumerable<(string Root, string Source)> scanDirs)
    {
        _scanDirs = scanDirs.ToArray();
    }

    public static (string Root, string Source)[] GetDefaultScanDirectories()
    {
        var dirs = new List<(string Root, string Source)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfNew(string path, string source)
        {
            if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                dirs.Add((path, source));
        }

        foreach (var pkgRoot in Installer.GetInstalledPackagesRoots())
        {
            AddIfNew(Path.Combine(pkgRoot, "Community"), "Community");
            AddIfNew(Path.Combine(pkgRoot, "Official", "OneStore"), "Official");
            AddIfNew(Path.Combine(pkgRoot, "Official", "Steam"), "Official");
            AddIfNew(Path.Combine(pkgRoot, "Official2024", "OneStore"), "Official");
            AddIfNew(Path.Combine(pkgRoot, "Official2024", "Steam"), "Official");
            AddIfNew(Path.Combine(pkgRoot, "StreamedPackages"), "Streamed");
        }

        return dirs.ToArray();
    }

    public AirportSceneryEntry[] ScanAirports(IEnumerable<string> icaos)
    {
        var targetIcaos = icaos
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim().ToUpperInvariant())
            .Where(s => s.Length is >= 3 and <= 4)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (targetIcaos.Length == 0) return [];

        var regexByIcao = targetIcaos.ToDictionary(
            icao => icao,
            icao => new Regex($@"(?<![A-Z0-9]){Regex.Escape(icao)}(?![A-Z0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled),
            StringComparer.Ordinal);

        // Best match per ICAO (Community addons take precedence over Official/Streamed)
        var bestByIcao = new Dictionary<string, AirportSceneryEntry>(StringComparer.Ordinal);

        foreach (var (root, source) in _scanDirs)
        {
            if (!Directory.Exists(root)) continue;

            IEnumerable<string> packageDirs;
            try { packageDirs = Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly); }
            catch (Exception) { continue; }

            foreach (var pkgDir in packageDirs)
            {
                var folderName = Path.GetFileName(pkgDir);
                if (string.IsNullOrWhiteSpace(folderName)) continue;

                // Quick filter: skip non-matching folders unless manifest might contain the ICAO
                var manifestPath = Path.Combine(pkgDir, "manifest.json");
                var folderMatchedIcaos = targetIcaos
                    .Where(icao => regexByIcao[icao].IsMatch(folderName))
                    .ToArray();

                // Read manifest.json if folder matched ICAO, is in Community, or looks like a scenery/airport package
                ManifestInfo? manifest = null;
                if (folderMatchedIcaos.Length > 0 ||
                    string.Equals(source, "Community", StringComparison.OrdinalIgnoreCase) ||
                    folderName.Contains("airport", StringComparison.OrdinalIgnoreCase) ||
                    Directory.Exists(Path.Combine(pkgDir, "scenery")))
                {
                    manifest = TryReadManifest(manifestPath);
                }

                // Filter out non-scenery addons (liveries, aircraft, utilities, GSX profiles, etc.)
                if (manifest is not null && !IsSceneryContentType(manifest.ContentType, pkgDir))
                    continue;
                if (manifest is null && folderMatchedIcaos.Length > 0 && !Directory.Exists(Path.Combine(pkgDir, "scenery")))
                    continue;

                foreach (var icao in targetIcaos)
                {
                    var rx = regexByIcao[icao];
                    var matched = rx.IsMatch(folderName) ||
                                  (manifest is not null && !string.IsNullOrWhiteSpace(manifest.Title) && rx.IsMatch(manifest.Title));

                    if (!matched) continue;

                    var entry = new AirportSceneryEntry(
                        Icao: icao,
                        PackageFolder: folderName,
                        Title: manifest?.Title is { Length: > 0 } t ? t : folderName,
                        Creator: manifest?.Creator ?? string.Empty,
                        Version: manifest?.PackageVersion ?? string.Empty,
                        Source: source);

                    if (!bestByIcao.TryGetValue(icao, out var existing) ||
                        SourcePriority(entry.Source) > SourcePriority(existing.Source))
                    {
                        bestByIcao[icao] = entry;
                    }
                }
            }
        }

        return targetIcaos
            .Select(icao => bestByIcao.TryGetValue(icao, out var found) ? found : AirportSceneryEntry.DefaultFor(icao))
            .ToArray();
    }

    private static int SourcePriority(string source) => source switch
    {
        "Community" => 3,
        "Official" => 2,
        "Streamed" => 1,
        _ => 0
    };

    private static bool IsSceneryContentType(string contentType, string pkgDir)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return Directory.Exists(Path.Combine(pkgDir, "scenery"));

        return string.Equals(contentType, "SCENERY", StringComparison.OrdinalIgnoreCase);
    }

    private static ManifestInfo? TryReadManifest(string manifestPath)
    {
        if (!File.Exists(manifestPath)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath));
            var root = doc.RootElement;
            return new(
                ContentType: GetStr(root, "content_type"),
                Title: GetStr(root, "title"),
                Creator: GetStr(root, "creator"),
                PackageVersion: GetStr(root, "package_version"));
        }
        catch (Exception)
        {
            return null;
        }

        static string GetStr(JsonElement root, string prop) =>
            root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()?.Trim() ?? string.Empty
                : string.Empty;
    }

    private sealed record ManifestInfo(string ContentType, string Title, string Creator, string PackageVersion);
}
