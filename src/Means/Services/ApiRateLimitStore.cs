namespace Means.Services;

public sealed class ApiRateLimitStore
{
    private const int MaxEntries = 50_000;
    private readonly object _cleanupSync = new();
    private readonly Dictionary<string, FixedWindowCounter> _counters = new(StringComparer.Ordinal);
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public bool TryAcquire(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        DateTimeOffset now,
        out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (permitLimit >= int.MaxValue)
        {
            return true;
        }

        permitLimit = Math.Max(1, permitLimit);
        window = window <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : window;
        CleanupExpiredCounters(now);

        lock (_cleanupSync)
        {
            if (!_counters.TryGetValue(partitionKey, out var counter))
            {
                if (_counters.Count >= MaxEntries)
                {
                    EvictExpiredLocked(now, TimeSpan.FromMinutes(10));
                    if (_counters.Count >= MaxEntries)
                    {
                        partitionKey = "__overflow__";
                        if (_counters.TryGetValue(partitionKey, out counter) && now < counter.WindowStartedAt + window)
                        {
                            if (counter.Count < permitLimit)
                            {
                                counter.Count++;
                                return true;
                            }

                            retryAfter = counter.WindowStartedAt + window - now;
                            return false;
                        }
                    }
                }

                _counters[partitionKey] = new FixedWindowCounter(now, 1);
                return true;
            }

            if (now >= counter.WindowStartedAt + window)
            {
                counter.WindowStartedAt = now;
                counter.Count = 1;
                return true;
            }

            if (counter.Count < permitLimit)
            {
                counter.Count++;
                return true;
            }

            retryAfter = counter.WindowStartedAt + window - now;
            return false;
        }
    }

    private void CleanupExpiredCounters(DateTimeOffset now)
    {
        if (now - _lastCleanup < TimeSpan.FromMinutes(1))
        {
            return;
        }

        lock (_cleanupSync)
        {
            if (now - _lastCleanup < TimeSpan.FromMinutes(1))
            {
                return;
            }

            EvictExpiredLocked(now, TimeSpan.FromMinutes(10));
            _lastCleanup = now;
        }
    }

    private void EvictExpiredLocked(DateTimeOffset now, TimeSpan maxAge)
    {
        var cutoff = now.Subtract(maxAge);
        List<string>? toRemove = null;
        foreach (var pair in _counters)
        {
            if (pair.Value.WindowStartedAt < cutoff)
            {
                toRemove ??= [];
                toRemove.Add(pair.Key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var key in toRemove)
            {
                _counters.Remove(key);
            }
        }
    }

    private sealed class FixedWindowCounter(DateTimeOffset windowStartedAt, int count)
    {
        public DateTimeOffset WindowStartedAt { get; set; } = windowStartedAt;
        public int Count { get; set; } = count;
    }
}
