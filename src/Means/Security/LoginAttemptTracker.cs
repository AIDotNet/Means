using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace Means.Security;

/// <summary>
/// In-memory brute-force guard for the console login endpoint.
/// Failures are tracked per source IP and per user name using a sliding window. Once a key reaches its
/// threshold it is locked out with exponential backoff. Tracking is process-local: in a multi-node
/// deployment each node enforces its own view, so deployments behind an untrusted proxy should also
/// enforce network-level throttling.
/// </summary>
public sealed class LoginAttemptTracker
{
    private const int MaxTrackedKeys = 20_000;
    private const int MaxRetainedFailures = 64;
    private const int MaxBackoffExponent = 16;

    private readonly object _sync = new();
    private readonly Dictionary<string, AttemptState> _states = [with(StringComparer.Ordinal)];
    private DateTimeOffset _lastCleanup = DateTimeOffset.MinValue;

    /// <summary>
    /// Returns whether the current client/user pair may attempt a login. This never creates tracking
    /// state, so unauthenticated traffic with random user names cannot grow the dictionary.
    /// </summary>
    public LoginAttemptStatus Check(string? clientIp, string? userName, DateTimeOffset now, ConsoleOptions options)
    {
        lock (_sync)
        {
            CleanupLocked(now, options);
            _states.TryGetValue(ClientKey(clientIp), out var ipState);
            _states.TryGetValue(UserKey(userName), out var userState);
            PruneLocked(ipState, now, options);
            PruneLocked(userState, now, options);
            return BuildStatus(ipState, userState, now, options);
        }
    }

    /// <summary>
    /// Records a failed credential check and returns the resulting lockout state. Both the source IP and
    /// the user name are incremented so rotating either dimension cannot bypass the guard.
    /// </summary>
    public LoginAttemptStatus RecordFailure(string? clientIp, string? userName, DateTimeOffset now, ConsoleOptions options)
    {
        lock (_sync)
        {
            CleanupLocked(now, options);
            var ipState = GetOrAddLocked(ClientKey(clientIp), now);
            var userState = GetOrAddLocked(UserKey(userName), now);
            RegisterFailureLocked(ipState, now, options, options.MaxFailedAttemptsPerIp);
            RegisterFailureLocked(userState, now, options, options.MaxFailedAttemptsPerUser);
            return BuildStatus(ipState, userState, now, options);
        }
    }

    /// <summary>
    /// Clears the failure history for a successful authentication. A legitimate login from a shared NAT
    /// address should not leave other users of that address locked out.
    /// </summary>
    public void RecordSuccess(string? clientIp, string? userName)
    {
        lock (_sync)
        {
            _states.Remove(ClientKey(clientIp));
            _states.Remove(UserKey(userName));
        }
    }

    private static void RegisterFailureLocked(AttemptState state, DateTimeOffset now, ConsoleOptions options, int threshold)
    {
        threshold = Math.Max(1, threshold);
        var window = TimeSpan.FromMinutes(Math.Max(1, options.FailureWindowMinutes));

        state.LastSeen = now;
        TrimExpiredLocked(state, now, window);

        state.Failures.Enqueue(now);
        // Retain at least the configured threshold so a large threshold can still trigger a lockout,
        // while the default (small) threshold stays bounded by MaxRetainedFailures.
        var retainLimit = Math.Max(MaxRetainedFailures, threshold);
        while (state.Failures.Count > retainLimit)
        {
            state.Failures.Dequeue();
        }

        if (state.Failures.Count < threshold)
        {
            return;
        }

        var exponent = Math.Clamp(state.Failures.Count - threshold, 0, MaxBackoffExponent);
        var lockoutSeconds = Math.Min(
            Math.Max(1, options.InitialLockoutSeconds) * Math.Pow(2, exponent),
            Math.Max(1, options.MaxLockoutSeconds));
        state.LockedUntil = now.AddSeconds(lockoutSeconds);
    }

    private static LoginAttemptStatus BuildStatus(
        AttemptState? ipState,
        AttemptState? userState,
        DateTimeOffset now,
        ConsoleOptions options)
    {
        var retryAfter = TimeSpan.Zero;
        if (ipState is not null && ipState.LockedUntil > now)
        {
            retryAfter = ipState.LockedUntil - now;
        }

        if (userState is not null && userState.LockedUntil > now && userState.LockedUntil - now > retryAfter)
        {
            retryAfter = userState.LockedUntil - now;
        }

        if (retryAfter > TimeSpan.Zero)
        {
            return new LoginAttemptLockedOut(retryAfter);
        }

        var remaining = Math.Min(
            RemainingAttempts(ipState, options.MaxFailedAttemptsPerIp),
            RemainingAttempts(userState, options.MaxFailedAttemptsPerUser));
        return new LoginAttemptAllowed(remaining);
    }

    private static int RemainingAttempts(AttemptState? state, int threshold)
    {
        var normalizedThreshold = Math.Max(1, threshold);
        return state is null
            ? normalizedThreshold
            : Math.Max(0, normalizedThreshold - state.Failures.Count);
    }

    private static void PruneLocked(AttemptState? state, DateTimeOffset now, ConsoleOptions options)
    {
        if (state is null)
        {
            return;
        }

        TrimExpiredLocked(state, now, TimeSpan.FromMinutes(Math.Max(1, options.FailureWindowMinutes)));
    }

    private static void TrimExpiredLocked(AttemptState state, DateTimeOffset now, TimeSpan window)
    {
        while (state.Failures.Count > 0 && now - state.Failures.Peek() > window)
        {
            state.Failures.Dequeue();
        }
    }

    private void CleanupLocked(DateTimeOffset now, ConsoleOptions options)
    {
        if (now - _lastCleanup < TimeSpan.FromMinutes(1))
        {
            return;
        }

        _lastCleanup = now;
        var cutoff = now - TimeSpan.FromMinutes(Math.Max(1, options.FailureWindowMinutes));
        List<string>? expired = null;
        foreach (var pair in _states)
        {
            if (pair.Value.LockedUntil <= now && pair.Value.LastSeen < cutoff)
            {
                expired ??= [];
                expired.Add(pair.Key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var key in expired)
        {
            _states.Remove(key);
        }
    }

    private AttemptState GetOrAddLocked(string key, DateTimeOffset now)
    {
        if (_states.TryGetValue(key, out var state))
        {
            state.LastSeen = now;
            return state;
        }

        if (_states.Count >= MaxTrackedKeys)
        {
            EvictOldestLocked(now);
        }

        state = new AttemptState { LastSeen = now };
        _states[key] = state;
        return state;
    }

    private void EvictOldestLocked(DateTimeOffset now)
    {
        var target = Math.Max(1, _states.Count / 10);
        var candidates = _states
            .Where(pair => pair.Value.LockedUntil <= now)
            .OrderBy(pair => pair.Value.LastSeen)
            .Take(target)
            .Select(pair => pair.Key)
            .ToArray();

        // If every tracked key is currently locked out, prefer bounded memory over preserving all
        // lockouts. A single node only ever holds a bounded number of distinct keys.
        if (candidates.Length == 0)
        {
            candidates = _states
                .OrderBy(pair => pair.Value.LastSeen)
                .Take(target)
                .Select(pair => pair.Key)
                .ToArray();
        }

        foreach (var key in candidates)
        {
            _states.Remove(key);
        }
    }

    private static string ClientKey(string? clientIp)
    {
        if (string.IsNullOrWhiteSpace(clientIp))
        {
            return "ip:unknown";
        }

        var trimmed = clientIp.Trim();
        if (IPAddress.TryParse(trimmed, out var address))
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            return "ip:" + address;
        }

        return "ip:" + (trimmed.Length > 128 ? HashKey(trimmed) : trimmed);
    }

    private static string UserKey(string? userName)
    {
        var normalized = (userName ?? string.Empty).Trim();
        if (normalized.Length > 256)
        {
            normalized = normalized[..256];
        }

        // Hashing keeps the dictionary key bounded and avoids storing raw credentials-adjacent input.
        return "user:" + HashKey(normalized.ToLowerInvariant());
    }

    private static string HashKey(string value)
    {
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private sealed class AttemptState
    {
        public Queue<DateTimeOffset> Failures { get; } = new();

        public DateTimeOffset LastSeen { get; set; }

        public DateTimeOffset LockedUntil { get; set; }
    }
}

/// <summary>Login attempt is permitted with the specified number of remaining failures before lockout.</summary>
public readonly record struct LoginAttemptAllowed(int RemainingAttempts);

/// <summary>Login attempt is currently locked out for <see cref="RetryAfter"/>.</summary>
public readonly record struct LoginAttemptLockedOut(TimeSpan RetryAfter);

/// <summary>
/// Non-boxing C# 15 union representing the result of a login attempt check or failure registration.
/// Eliminates the impossible state where both <c>RetryAfter</c> and <c>RemainingAttempts</c> coexist.
/// </summary>
[Union]
public readonly struct LoginAttemptStatus : IUnion
{
    private readonly byte _tag;
    private readonly TimeSpan _retryAfter;
    private readonly int _remainingAttempts;

    public LoginAttemptStatus(LoginAttemptAllowed value)
    {
        _tag = 1;
        _remainingAttempts = value.RemainingAttempts;
        _retryAfter = TimeSpan.Zero;
    }

    public LoginAttemptStatus(LoginAttemptLockedOut value)
    {
        _tag = 2;
        _retryAfter = value.RetryAfter;
        _remainingAttempts = 0;
    }

    public object? Value => _tag switch
    {
        1 => new LoginAttemptAllowed(_remainingAttempts),
        2 => new LoginAttemptLockedOut(_retryAfter),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out LoginAttemptAllowed value)
    {
        value = _tag == 1 ? new LoginAttemptAllowed(_remainingAttempts) : default;
        return _tag == 1;
    }

    public bool TryGetValue(out LoginAttemptLockedOut value)
    {
        value = _tag == 2 ? new LoginAttemptLockedOut(_retryAfter) : default;
        return _tag == 2;
    }
}
