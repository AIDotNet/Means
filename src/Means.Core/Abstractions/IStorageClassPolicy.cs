namespace Means.Core;

/// <summary>
/// Resolves and validates S3 storage classes and maps them to storage tier profiles.
/// </summary>
public interface IStorageClassPolicy
{
    public static IStorageClassPolicy Default => DefaultStorageClassPolicy.DefaultInstance;

    IReadOnlyList<StorageClassProfile> ListProfiles();

    StorageClassProfile? Resolve(string? storageClass);

    string ValidateOrDefault(string? storageClass);
}

public sealed class DefaultStorageClassPolicy : IStorageClassPolicy
{
    internal static readonly DefaultStorageClassPolicy DefaultInstance = new();

    private static readonly StorageClassProfile[] Profiles =
    [
        new(
            StorageClasses.Standard,
            "Hot",
            DefaultCompression: false,
            ErasureProfileId: null,
            Description: "Standard general-purpose storage for frequently accessed data."),
        new(
            StorageClasses.StandardIa,
            "Warm",
            DefaultCompression: false,
            ErasureProfileId: null,
            Description: "Infrequent access storage for long-lived, less frequently accessed data."),
        new(
            StorageClasses.OnezoneIa,
            "Warm",
            DefaultCompression: false,
            ErasureProfileId: null,
            Description: "Single-zone infrequent access storage for lower-cost secondary copies."),
        new(
            StorageClasses.Glacier,
            "Cold",
            DefaultCompression: true,
            ErasureProfileId: null,
            Description: "Archive storage for long-term data retention and retrieval."),
        new(
            StorageClasses.DeepArchive,
            "Archive",
            DefaultCompression: true,
            ErasureProfileId: null,
            Description: "Lowest-cost deep archive storage for long-term compliance and preservation."),
        new(
            StorageClasses.ReducedRedundancy,
            "Hot",
            DefaultCompression: false,
            ErasureProfileId: null,
            Description: "Reduced redundancy storage for noncritical, reproducible data."),
        new(
            StorageClasses.IntelligentTiering,
            "Auto",
            DefaultCompression: false,
            ErasureProfileId: null,
            Description: "Automatic cost optimization across frequent and infrequent access tiers.")
    ];

    private static readonly Dictionary<string, StorageClassProfile> ProfilesByName =
        Profiles.ToDictionary(profile => profile.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<StorageClassProfile> ListProfiles() => Profiles;

    public StorageClassProfile? Resolve(string? storageClass)
    {
        if (string.IsNullOrWhiteSpace(storageClass))
        {
            return Profiles[0];
        }

        return ProfilesByName.TryGetValue(storageClass.Trim(), out var profile) ? profile : null;
    }

    public string ValidateOrDefault(string? storageClass)
    {
        if (string.IsNullOrWhiteSpace(storageClass))
        {
            return StorageClasses.Standard;
        }

        if (ProfilesByName.TryGetValue(storageClass.Trim(), out var profile))
        {
            return profile.Name;
        }

        throw new MeansException(
            MeansErrorCodes.InvalidStorageClass,
            $"The storage class '{storageClass.Trim()}' is not valid.",
            400);
    }
}
