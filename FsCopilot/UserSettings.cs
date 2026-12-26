namespace FsCopilot;

using System.Text.Json;

/// <summary>
/// Lightweight, NativeAOT-safe local user settings persisted in %LOCALAPPDATA%\FsCopilot\settings.json.
/// </summary>
public sealed class UserSettings
{
    private readonly string _filePath;
    private readonly Lock _gate = new();

    public string SimBriefUser { get; private set; } = string.Empty;

    public UserSettings(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FsCopilot",
            "settings.json");

        Load();
    }

    public void SetSimBriefUser(string? user)
    {
        var trimmed = user?.Trim() ?? string.Empty;
        lock (_gate)
        {
            if (string.Equals(SimBriefUser, trimmed, StringComparison.Ordinal))
                return;
            SimBriefUser = trimmed;
            SaveLocked();
        }
    }

    private void Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath)) return;
                var json = File.ReadAllText(_filePath);
                if (string.IsNullOrWhiteSpace(json)) return;

                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("simBriefUser", out var prop) &&
                    prop.ValueKind == JsonValueKind.String)
                {
                    SimBriefUser = prop.GetString()?.Trim() ?? string.Empty;
                }
            }
            catch (Exception e)
            {
                Log.Debug(e, "[Settings] Failed to load user settings from {Path}", _filePath);
            }
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteString("simBriefUser", SimBriefUser);
                writer.WriteEndObject();
            }

            File.WriteAllBytes(_filePath, ms.ToArray());
        }
        catch (Exception e)
        {
            Log.Warning(e, "[Settings] Failed to save user settings to {Path}", _filePath);
        }
    }
}
