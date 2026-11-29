namespace Means.Core;

public sealed record RemoteReplicationObject(
    string Key,
    string ContentType,
    long ContentLength,
    Stream Content,
    IReadOnlyDictionary<string, string> Metadata,
    IReadOnlyDictionary<string, string> Tags,
    string? CacheControl,
    string? ContentDisposition);

/// <summary>
/// Client abstraction for replicating objects and delete markers to a remote S3-compatible Means cluster.
/// </summary>
public interface IObjectReplicationClient
{
    Task ReplicateObjectAsync(
        ReplicationDestination destination,
        RemoteReplicationObject sourceObject,
        CancellationToken cancellationToken);

    Task ReplicateDeleteMarkerAsync(
        ReplicationDestination destination,
        string key,
        CancellationToken cancellationToken);
}
