using System.Text.Json.Serialization;

namespace Means.Core;

/// <summary>
/// Built-in console RBAC roles.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConsoleUserRole>))]
public enum ConsoleUserRole
{
    Admin,
    Operator,
    Auditor,
    ReadOnly
}

/// <summary>
/// Configurable console user account with role binding.
/// </summary>
public sealed class ConsoleUserAccount
{
    public ConsoleUserAccount()
    {
    }

    public ConsoleUserAccount(
        string userName,
        string password,
        ConsoleUserRole role = ConsoleUserRole.ReadOnly,
        bool enabled = true,
        string? tenantId = null)
    {
        UserName = userName;
        Password = password;
        Role = role;
        Enabled = enabled;
        TenantId = tenantId;
    }

    public string UserName { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    public ConsoleUserRole Role { get; set; } = ConsoleUserRole.ReadOnly;

    public bool Enabled { get; set; } = true;

    public string? TenantId { get; set; }
}

/// <summary>
/// Logical tenant namespace used to isolate IAM identities, access keys, and S3 buckets.
/// </summary>
public sealed record IamTenant(
    string TenantId,
    string Name,
    bool Enabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null,
    string? Description = null);

/// <summary>
/// IAM user identity with optional tenant scope, managed/inline policies, access keys, and console RBAC binding.
/// </summary>
public sealed record IamUser(
    string UserName,
    string Arn,
    bool Enabled,
    DateTimeOffset CreatedAt,
    string? TenantId = null,
    IReadOnlyList<string>? AttachedPolicies = null,
    string? InlinePolicyJson = null,
    IReadOnlyList<string>? AccessKeys = null,
    ConsoleUserRole? ConsoleRole = null,
    string? ConsolePasswordHash = null);

/// <summary>
/// IAM role assumable via AWS STS AssumeRole with trust policy and permission policies.
/// </summary>
public sealed record IamRole(
    string RoleName,
    string Arn,
    string AssumeRolePolicyJson,
    bool Enabled,
    DateTimeOffset CreatedAt,
    string? TenantId = null,
    IReadOnlyList<string>? AttachedPolicies = null,
    string? InlinePolicyJson = null,
    int MaxSessionDurationSeconds = 3600);

/// <summary>
/// Named reusable IAM policy document.
/// </summary>
public sealed record IamPolicy(
    string PolicyName,
    string Arn,
    string PolicyJson,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? TenantId = null,
    string? Description = null);

/// <summary>
/// Short-lived STS session credential produced by AssumeRole or GetSessionToken.
/// </summary>
public sealed record StsSessionCredential(
    string AccessKeyId,
    string SecretAccessKey,
    string SessionToken,
    DateTimeOffset Expiration,
    string PrincipalArn,
    string? AssumedRoleName = null,
    string? RoleSessionName = null,
    string? SourceAccessKey = null,
    string? TenantId = null,
    string? UserName = null,
    string? InlinePolicyJson = null,
    IReadOnlyList<string>? EffectivePolicies = null);

/// <summary>
/// Result of rotating an existing access key into a replacement key.
/// </summary>
public sealed record AccessKeyRotationResult(
    string PreviousAccessKey,
    bool PreviousKeyDisabled,
    AccessKeySecretResult NewKey,
    DateTimeOffset RotatedAt);
