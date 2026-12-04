namespace Means.Protocol.S3;

/// <summary>
/// C# 15 extension indexers for S3 protocol stream and framing primitives.
/// </summary>
public static class S3ProtocolExtensions
{
    extension(AwsChunkedStream stream)
    {
        public string? this[string trailerName] =>
            stream.Trailers.TryGetValue(trailerName, out var value) && !string.IsNullOrWhiteSpace(value)
                ? value
                : null;
    }
}
