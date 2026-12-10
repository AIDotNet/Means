using System.Globalization;

namespace Means.Core;

/// <summary>
/// 128-bit style Hybrid Logical Clock timestamp for deterministic cross-pool object ordering.
/// Format: "{physicalMs:D16}-{logical:D6}-{nodeId}" (lexicographically sortable).
/// </summary>
public readonly record struct HlcTimestamp(
    long PhysicalTimeMs,
    int LogicalCounter,
    string NodeId) : IComparable<HlcTimestamp>
{
    public static readonly HlcTimestamp MinValue = new(0, 0, string.Empty);

    public int CompareTo(HlcTimestamp other)
    {
        var physicalCompare = PhysicalTimeMs.CompareTo(other.PhysicalTimeMs);
        if (physicalCompare != 0)
        {
            return physicalCompare;
        }

        var logicalCompare = LogicalCounter.CompareTo(other.LogicalCounter);
        if (logicalCompare != 0)
        {
            return logicalCompare;
        }

        return string.CompareOrdinal(NodeId ?? string.Empty, other.NodeId ?? string.Empty);
    }

    public string Format()
    {
        var safeNode = string.IsNullOrWhiteSpace(NodeId) ? "local" : NodeId.Trim();
        return $"{Math.Max(0, PhysicalTimeMs):D16}-{Math.Max(0, LogicalCounter):D6}-{safeNode}";
    }

    public static bool TryParse(string? raw, out HlcTimestamp timestamp)
    {
        timestamp = MinValue;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var firstDash = raw.IndexOf('-');
        if (firstDash <= 0)
        {
            return false;
        }

        var secondDash = raw.IndexOf('-', firstDash + 1);
        if (secondDash <= firstDash + 1 || secondDash >= raw.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(raw.AsSpan(0, firstDash), NumberStyles.None, CultureInfo.InvariantCulture, out var physicalMs)
            || !int.TryParse(raw.AsSpan(firstDash + 1, secondDash - firstDash - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var logical))
        {
            return false;
        }

        var nodeId = raw[(secondDash + 1)..];
        timestamp = new HlcTimestamp(physicalMs, logical, nodeId);
        return true;
    }

    public static HlcTimestamp FromFallback(DateTimeOffset lastModified, string nodeId = "")
    {
        return new HlcTimestamp(Math.Max(0, lastModified.ToUnixTimeMilliseconds()), 0, nodeId);
    }

    public static int CompareStrings(string? left, DateTimeOffset leftFallback, string? right, DateTimeOffset rightFallback)
    {
        var leftClock = TryParse(left, out var parsedLeft) ? parsedLeft : FromFallback(leftFallback);
        var rightClock = TryParse(right, out var parsedRight) ? parsedRight : FromFallback(rightFallback);
        return leftClock.CompareTo(rightClock);
    }

    public override string ToString() => Format();
}

/// <summary>
/// Thread-safe per-node Hybrid Logical Clock generator.
/// </summary>
public sealed class HybridLogicalClock
{
    private readonly Lock _sync = new();
    private readonly string _nodeId;
    private long _lastPhysicalMs;
    private int _logicalCounter;

    public HybridLogicalClock(string nodeId)
    {
        _nodeId = string.IsNullOrWhiteSpace(nodeId) ? Environment.MachineName : nodeId.Trim();
    }

    public string NodeId => _nodeId;

    public HlcTimestamp Next()
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sync)
        {
            if (nowMs > _lastPhysicalMs)
            {
                _lastPhysicalMs = nowMs;
                _logicalCounter = 0;
            }
            else
            {
                _logicalCounter++;
            }

            return new HlcTimestamp(_lastPhysicalMs, _logicalCounter, _nodeId);
        }
    }

    public HlcTimestamp Receive(HlcTimestamp remote)
    {
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        lock (_sync)
        {
            var maxPhysical = Math.Max(nowMs, Math.Max(_lastPhysicalMs, remote.PhysicalTimeMs));
            if (maxPhysical == _lastPhysicalMs && maxPhysical == remote.PhysicalTimeMs)
            {
                _logicalCounter = Math.Max(_logicalCounter, remote.LogicalCounter) + 1;
            }
            else if (maxPhysical == _lastPhysicalMs)
            {
                _logicalCounter++;
            }
            else if (maxPhysical == remote.PhysicalTimeMs)
            {
                _logicalCounter = remote.LogicalCounter + 1;
            }
            else
            {
                _logicalCounter = 0;
            }

            _lastPhysicalMs = maxPhysical;
            return new HlcTimestamp(_lastPhysicalMs, _logicalCounter, _nodeId);
        }
    }

    public HlcTimestamp Receive(string? remoteHeader)
    {
        return HlcTimestamp.TryParse(remoteHeader, out var remote) ? Receive(remote) : Next();
    }
}
