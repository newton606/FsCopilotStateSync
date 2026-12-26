namespace FsCopilot.Connection;

using System.Text.Encodings.Web;
using System.Text.Json;

/// <summary>
/// Splits and reassembles JSON messages that exceed the 512-byte SimConnect StrMsg limit
/// between the in-sim HTML/JS bridge (bus.js) and the desktop SimClient.
/// Messages within the single-frame budget pass through unmodified.
/// </summary>
public sealed class CommBusChunker
{
    // Leave safe headroom under the 512-byte ANSI StrMsg buffer (including null terminator)
    public const int MaxRawFrameBytes = 480;
    public const int InitialChunkDataChars = 340;
    public static readonly TimeSpan StaleBufferTtl = TimeSpan.FromSeconds(5);

    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PartialMessage> _partials = new(StringComparer.Ordinal);
    private long _nextId;

    public CommBusChunker(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Encodes a JSON message into 1 frame if it fits, or N chunk envelope frames if larger.
    /// </summary>
    public IReadOnlyList<string> Split(string json)
    {
        if (Encoding.UTF8.GetByteCount(json) <= MaxRawFrameBytes)
            return [json];

        var id = $"c{Interlocked.Increment(ref _nextId)}";
        var slices = new List<string>();

        // Dynamically size each slice so the JSON-encoded envelope is guaranteed <= MaxRawFrameBytes
        var offset = 0;
        while (offset < json.Length)
        {
            var len = Math.Min(InitialChunkDataChars, json.Length - offset);
            while (len > 1)
            {
                var candidate = EncodeChunkFrame(id, slices.Count, 999, json.Substring(offset, len));
                if (Encoding.UTF8.GetByteCount(candidate) <= MaxRawFrameBytes)
                    break;
                len = Math.Max(1, len * 3 / 4);
            }

            slices.Add(json.Substring(offset, len));
            offset += len;
        }

        var chunks = new List<string>(slices.Count);
        for (var i = 0; i < slices.Count; i++)
            chunks.Add(EncodeChunkFrame(id, i, slices.Count, slices[i]));

        return chunks;
    }

    private static string EncodeChunkFrame(string id, int index, int total, string slice)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("type", "chunk");
            w.WriteString("id", id);
            w.WriteNumber("i", index);
            w.WriteNumber("n", total);
            w.WriteString("d", slice);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>
    /// Feeds an incoming frame. Returns the complete JSON message once reassembled
    /// (or immediately for non-chunk messages), or null if still awaiting more chunks.
    /// </summary>
    public string? Receive(string frame)
    {
        if (string.IsNullOrWhiteSpace(frame)) return null;

        // Fast-path: non-chunk messages pass straight through
        if (!frame.Contains("\"chunk\"", StringComparison.Ordinal))
            return frame;

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(frame);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp) ||
                !string.Equals(typeProp.GetString(), "chunk", StringComparison.Ordinal))
            {
                return frame;
            }

            if (!root.TryGetProperty("id", out var idProp) ||
                !root.TryGetProperty("i", out var idxProp) ||
                !root.TryGetProperty("n", out var totalProp) ||
                !root.TryGetProperty("d", out var dataProp))
            {
                return null;
            }

            var id = idProp.GetString();
            var index = idxProp.GetInt32();
            var total = totalProp.GetInt32();
            var data = dataProp.GetString();

            if (string.IsNullOrEmpty(id) || total <= 0 || total > 256 || index < 0 || index >= total || data is null)
                return null;

            var now = _time.GetUtcNow();
            lock (_gate)
            {
                PruneStaleLocked(now);

                if (!_partials.TryGetValue(id, out var partial) || partial.Parts.Length != total)
                {
                    partial = new(new string?[total], now);
                    _partials[id] = partial;
                }

                if (partial.Parts[index] is null)
                    partial.ReceivedCount++;

                partial.Parts[index] = data;
                partial.UpdatedAt = now;

                if (partial.ReceivedCount < total)
                    return null;

                _partials.Remove(id);
                return string.Concat(partial.Parts);
            }
        }
    }

    private void PruneStaleLocked(DateTimeOffset now)
    {
        List<string>? expired = null;
        foreach (var (key, partial) in _partials)
        {
            if (now - partial.UpdatedAt > StaleBufferTtl)
                (expired ??= []).Add(key);
        }

        if (expired is null) return;
        foreach (var key in expired) _partials.Remove(key);
    }

    private sealed class PartialMessage(string?[] parts, DateTimeOffset updatedAt)
    {
        public string?[] Parts { get; } = parts;
        public int ReceivedCount { get; set; }
        public DateTimeOffset UpdatedAt { get; set; } = updatedAt;
    }
}
