namespace FsCopilot.Simulation.Pmdg;

public sealed record PmdgOptionsStatus(
    int FoundCount,
    int EnabledCount,
    string[] FilePaths)
{
    public bool IsFound => FoundCount > 0;
    public bool AllEnabled => FoundCount > 0 && EnabledCount == FoundCount;
    public bool PartiallyEnabled => EnabledCount > 0 && EnabledCount < FoundCount;
}

/// <summary>
/// Discovers PMDG 777 work folders (MSFS 2024 & MSFS 2020, Store & Steam) and toggles
/// the official [SDK] broadcast flags in 777_Options.ini without disturbing any other settings.
/// </summary>
public sealed class PmdgOptionsManager
{
    private const string OptionsFileName = "777_Options.ini";
    private const string SdkSectionHeader = "[SDK]";

    public static readonly string[] RequiredSdkKeys =
    [
        "EnableDataBroadcast",
        "EnableCDUBroadcast.0",
        "EnableCDUBroadcast.1",
        "EnableCDUBroadcast.2"
    ];

    private readonly IReadOnlyList<string> _searchRoots;

    public PmdgOptionsManager()
        : this(GetDefaultSearchRoots())
    {
    }

    public PmdgOptionsManager(IEnumerable<string> searchRoots)
    {
        _searchRoots = searchRoots.ToArray();
    }

    public static string[] GetDefaultSearchRoots()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        return
        [
            // MSFS 2024 (MS Store)
            Path.Combine(localAppData, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalState", "WASM", "MSFS2024"),
            Path.Combine(localAppData, "Packages", "Microsoft.Limitless_8wekyb3d8bbwe", "LocalState", "WASM", "MSFS2020"),
            // MSFS 2024 (Steam)
            Path.Combine(appData, "Microsoft Flight Simulator 2024", "WASM", "MSFS2024"),
            Path.Combine(appData, "Microsoft Flight Simulator 2024", "WASM", "MSFS2020"),
            // MSFS 2020 (MS Store)
            Path.Combine(localAppData, "Packages", "Microsoft.FlightSimulator_8wekyb3d8bbwe", "LocalState", "packages"),
            // MSFS 2020 (Steam)
            Path.Combine(appData, "Microsoft Flight Simulator", "Packages")
        ];
    }

    public string[] DiscoverOptionFiles()
    {
        var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var root in _searchRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "pmdg-aircraft-77*", SearchOption.TopDirectoryOnly))
                {
                    var workDir = Path.Combine(dir, "work");
                    if (!Directory.Exists(workDir)) continue;

                    var iniPath = Path.Combine(workDir, OptionsFileName);
                    // Include work folders even if 777_Options.ini hasn't been created yet so Enable can create it
                    results.Add(iniPath);
                }
            }
            catch (Exception e)
            {
                Log.Debug(e, "[PMDG777] Error scanning directory {Root}", root);
            }
        }

        return results.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public PmdgOptionsStatus GetStatus()
    {
        var files = DiscoverOptionFiles();
        var enabledCount = 0;

        foreach (var file in files)
        {
            if (AreBroadcastFlagsEnabled(file))
                enabledCount++;
        }

        return new(files.Length, enabledCount, files);
    }

    public PmdgOptionsStatus SetAllBroadcastFlags(bool enabled)
    {
        var files = DiscoverOptionFiles();
        foreach (var file in files)
        {
            try
            {
                SetBroadcastFlags(file, enabled);
                Log.Information("[PMDG777] Set SDK broadcast flags={Enabled} in {Path}", enabled, file);
            }
            catch (Exception e)
            {
                Log.Error(e, "[PMDG777] Failed to update {Path}", file);
            }
        }

        return GetStatus();
    }

    public static bool AreBroadcastFlagsEnabled(string iniPath)
    {
        if (!File.Exists(iniPath)) return false;

        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inSdk = false;

        foreach (var rawLine in File.ReadAllLines(iniPath))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('#'))
                continue;

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inSdk = string.Equals(line, SdkSectionHeader, StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inSdk) continue;

            var eq = line.IndexOf('=');
            if (eq <= 0) continue;

            var key = line[..eq].Trim();
            var val = line[(eq + 1)..].Trim();
            found[key] = val;
        }

        return RequiredSdkKeys.All(k => found.TryGetValue(k, out var v) && v == "1");
    }

    public static void SetBroadcastFlags(string iniPath, bool enabled)
    {
        var dir = Path.GetDirectoryName(iniPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var targetVal = enabled ? "1" : "0";
        var lines = File.Exists(iniPath)
            ? File.ReadAllLines(iniPath).ToList()
            : [];

        var updated = UpdateIniLines(lines, targetVal);
        File.WriteAllLines(iniPath, updated, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    internal static List<string> UpdateIniLines(IReadOnlyList<string> inputLines, string targetValue)
    {
        var result = new List<string>(inputLines.Count + RequiredSdkKeys.Length + 2);
        var writtenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredSet = new HashSet<string>(RequiredSdkKeys, StringComparer.OrdinalIgnoreCase);

        var sdkSectionFound = false;
        var inSdkSection = false;

        for (var i = 0; i < inputLines.Count; i++)
        {
            var raw = inputLines[i];
            var trimmed = raw.Trim();

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']'))
            {
                if (inSdkSection)
                {
                    AppendMissingKeys(result, writtenKeys, targetValue);
                    inSdkSection = false;
                }

                if (string.Equals(trimmed, SdkSectionHeader, StringComparison.OrdinalIgnoreCase))
                {
                    sdkSectionFound = true;
                    inSdkSection = true;
                }

                result.Add(raw);
                continue;
            }

            if (inSdkSection && trimmed.Length > 0 && !trimmed.StartsWith(';') && !trimmed.StartsWith('#'))
            {
                var eq = trimmed.IndexOf('=');
                if (eq > 0)
                {
                    var key = trimmed[..eq].Trim();
                    if (requiredSet.Contains(key))
                    {
                        if (writtenKeys.Add(key))
                            result.Add($"{key}={targetValue}");
                        continue; // replace existing key in-place (deduplicating if repeated)
                    }
                }
            }

            result.Add(raw);
        }

        if (inSdkSection)
        {
            AppendMissingKeys(result, writtenKeys, targetValue);
        }
        else if (!sdkSectionFound)
        {
            if (result.Count > 0 && !string.IsNullOrWhiteSpace(result[^1]))
                result.Add(string.Empty);

            result.Add(SdkSectionHeader);
            AppendMissingKeys(result, writtenKeys, targetValue);
        }

        return result;

        static void AppendMissingKeys(List<string> dest, HashSet<string> written, string val)
        {
            foreach (var key in RequiredSdkKeys)
            {
                if (written.Add(key))
                    dest.Add($"{key}={val}");
            }
        }
    }
}
