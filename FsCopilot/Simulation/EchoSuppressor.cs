namespace FsCopilot.Simulation;

/// <summary>
/// Value-aware echo suppressor replacing count-only Skip logic.
/// Prevents remote-applied writes from looping back to peers without swallowing
/// genuine user changes to a different value.
/// </summary>
public sealed class EchoSuppressor
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Bucket> _buckets = new(StringComparer.Ordinal);

    public EchoSuppressor(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Expect a local sim echo matching <paramref name="expectedValue"/> within <paramref name="epsilon"/>.
    /// </summary>
    public void ExpectValue(string name, object expectedValue, double epsilon = StateValueComparer.DefaultEpsilon, TimeSpan? ttl = null)
    {
        var expiresAt = _time.GetUtcNow() + (ttl ?? DefaultTtl);
        var bucket = _buckets.GetOrAdd(name, static _ => new());
        lock (bucket.Gate)
        {
            PruneLocked(bucket, _time.GetUtcNow());
            bucket.ExpectedValues.Add(new(expectedValue, epsilon, expiresAt));
        }
    }

    /// <summary>
    /// Expect a stateless echo (e.g. H: or K: event, or cross-variable `skp:` link).
    /// </summary>
    public void ExpectAny(string name, TimeSpan? ttl = null)
    {
        var expiresAt = _time.GetUtcNow() + (ttl ?? DefaultTtl);
        var bucket = _buckets.GetOrAdd(name, static _ => new());
        lock (bucket.Gate)
        {
            PruneLocked(bucket, _time.GetUtcNow());
            bucket.AnyExpiries.Add(expiresAt);
        }
    }

    /// <summary>
    /// Returns true if the observed local emission matches a pending remote write echo
    /// and should not be rebroadcast.
    /// </summary>
    public bool ShouldSuppress(string name, object observedValue)
    {
        if (!_buckets.TryGetValue(name, out var bucket)) return false;

        var now = _time.GetUtcNow();
        var removeBucket = false;
        var suppressed = false;

        lock (bucket.Gate)
        {
            PruneLocked(bucket, now);

            for (var i = 0; i < bucket.ExpectedValues.Count; i++)
            {
                var entry = bucket.ExpectedValues[i];
                if (!StateValueComparer.AreEqual(observedValue, entry.Value, entry.Epsilon))
                    continue;

                bucket.ExpectedValues.RemoveAt(i);
                suppressed = true;
                break;
            }

            if (!suppressed && bucket.AnyExpiries.Count > 0)
            {
                bucket.AnyExpiries.RemoveAt(0);
                suppressed = true;
            }

            removeBucket = bucket.ExpectedValues.Count == 0 && bucket.AnyExpiries.Count == 0;
        }

        if (removeBucket) _buckets.TryRemove(name, out _);
        return suppressed;
    }

    public void Clear() => _buckets.Clear();

    public void Clear(string name) => _buckets.TryRemove(name, out _);

    private static void PruneLocked(Bucket bucket, DateTimeOffset now)
    {
        for (var i = bucket.ExpectedValues.Count - 1; i >= 0; i--)
        {
            if (bucket.ExpectedValues[i].ExpiresAt <= now)
                bucket.ExpectedValues.RemoveAt(i);
        }

        for (var i = bucket.AnyExpiries.Count - 1; i >= 0; i--)
        {
            if (bucket.AnyExpiries[i] <= now)
                bucket.AnyExpiries.RemoveAt(i);
        }
    }

    private sealed class Bucket
    {
        public readonly Lock Gate = new();
        public readonly List<ExpectedValueEntry> ExpectedValues = [];
        public readonly List<DateTimeOffset> AnyExpiries = [];
    }

    private readonly record struct ExpectedValueEntry(object Value, double Epsilon, DateTimeOffset ExpiresAt);
}
