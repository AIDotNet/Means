namespace Means.Core;

/// <summary>
/// Access-key credential used by SigV4 authentication.
/// SecretKey is stored here because this first implementation verifies signatures locally.
/// Optional PolicyJson is an access-key-scoped IAM-style boundary evaluated before bucket policy.
/// </summary>
public sealed record AccessKeyCredential(
    string AccessKey,
    string SecretKey,
    bool Enabled,
    string? PolicyJson = null,
    string? TenantId = null,
    string? UserName = null,
    string? PrincipalArn = null,
    bool IsTemporary = false,
    string? SessionToken = null,
    DateTimeOffset? ExpiresAt = null,
    string? AssumedRoleName = null,
    string? SessionPolicyJson = null,
    IReadOnlyList<string>? EffectivePolicies = null);
