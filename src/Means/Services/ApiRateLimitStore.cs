using System.Runtime.CompilerServices;

namespace Means.Services;

public readonly record struct RateLimitAllowed;

public readonly record struct RateLimitRejected(TimeSpan RetryAfter);

/// <summary>
/// Non-boxing C# 15 union representing the result of a fixed-window rate-limit check.
/// </summary>
[Union]
public readonly struct RateLimitDecision : IUnion
{
    private readonly byte _tag;
    private readonly TimeSpan _retryAfter;

    public RateLimitDecision(RateLimitAllowed value)
    {
        _ = value;
        _tag = 1;
        _retryAfter = TimeSpan.Zero;
    }

    public RateLimitDecision(RateLimitRejected value)
    {
        _tag = 2;
        _retryAfter = value.RetryAfter;
    }

    public object? Value => _tag switch
    {
        1 => new RateLimitAllowed(),
        2 => new RateLimitRejected(_retryAfter),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out RateLimitAllowed value)
    {
        value = default;
        return _tag == 1;
    }

    public bool TryGetValue(out RateLimitRejected value)
    {
        value = _tag == 2 ? new RateLimitRejected(_retryAfter) : default;
        return _tag == 2;
    }
}

public sealed class ApiRateLimitStore
{
    private const int MaxEntries = 50_000;
    private readonly object _cleanupSync = new();
    private readonly Dictionary<string, FixedWindowCounter> _counters = [with(StringComparer.Ordinal)];
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    public RateLimitDecision Acquire(
        string partitionKey,
        int permitLimit,
        TimeSpan window,
        DateTimeOffset now)
    {
        if (permitLimit >= int.MaxValue)
        {
            return new RateLimitAllowed();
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
                                return new RateLimitAllowed();
                            }

                            return new RateLimitRejected(counter.WindowStartedAt + window - now);
                        }
                    }
                }

                _counters[partitionKey] = new FixedWindowCounter(now, 1);
                return new RateLimitAllowed();
            }

            if (now >= counter.WindowStartedAt + window)
            {
                counter.WindowStartedAt = now;
                counter.Count = 1;
                return new RateLimitAllowed();
            }

            if (counter.Count < permitLimit)
            {
                counter.Count++;
                return new RateLimitAllowed();
            }

            return new RateLimitRejected(counter.WindowStartedAt + window - now);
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
