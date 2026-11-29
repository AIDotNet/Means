namespace Means.Core;

public static class ObjectLockEnabledValues
{
    public const string Enabled = "Enabled";
}

public static class ObjectLockModes
{
    public const string Governance = "GOVERNANCE";
    public const string Compliance = "COMPLIANCE";
}

public static class ObjectLegalHoldStatuses
{
    public const string On = "ON";
    public const string Off = "OFF";
}

public static class QuotaModes
{
    public const string Hard = "Hard";
    public const string Soft = "Soft";
}

public static class StorageClasses
{
    public const string Standard = "STANDARD";
    public const string StandardIa = "STANDARD_IA";
    public const string OnezoneIa = "ONEZONE_IA";
    public const string Glacier = "GLACIER";
    public const string DeepArchive = "DEEP_ARCHIVE";
    public const string ReducedRedundancy = "REDUCED_REDUNDANCY";
    public const string IntelligentTiering = "INTELLIGENT_TIERING";
}

public sealed record ObjectLockDefaultRetention(
    string Mode,
    int? Days = null,
    int? Years = null);

public sealed record ObjectLockConfiguration(
    string ObjectLockEnabled,
    ObjectLockDefaultRetention? DefaultRetention = null);

public sealed record ObjectRetention(
    string Mode,
    DateTimeOffset RetainUntilDate);

public sealed record ObjectLegalHold(string Status);

public sealed record BucketQuota(
    long? MaxBytes,
    long? MaxObjects,
    string Mode = QuotaModes.Hard);

public sealed record TenantQuota(
    string TenantId,
    long? MaxBytes,
    long? MaxObjects,
    string Mode = QuotaModes.Hard);

public sealed record QuotaUsage(
    long UsedBytes,
    long UsedObjects);

public sealed record QuotaCheckResult(
    bool Allowed,
    bool SoftLimitExceeded,
    string? Reason = null,
    long CurrentBytes = 0,
    long CurrentObjects = 0);

public sealed record StorageClassProfile(
    string Name,
    string Tier,
    bool DefaultCompression,
    string? ErasureProfileId,
    string Description);
