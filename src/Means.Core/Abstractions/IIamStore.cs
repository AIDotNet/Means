namespace Means.Core;

/// <summary>
/// Persistence boundary for IAM tenants, users, roles, policies, STS temporary sessions,
/// access-key rotation, and tenant-to-bucket ownership metadata.
/// </summary>
public interface IIamStore
{
    Task<IReadOnlyList<IamTenant>> ListTenantsAsync(CancellationToken cancellationToken);

    Task<IamTenant?> GetTenantAsync(string tenantId, CancellationToken cancellationToken);

    Task<IamTenant> CreateTenantAsync(
        string tenantId,
        string name,
        string? description,
        CancellationToken cancellationToken);

    Task DeleteTenantAsync(string tenantId, CancellationToken cancellationToken);

    Task<IReadOnlyList<IamUser>> ListUsersAsync(string? tenantId, CancellationToken cancellationToken);

    Task<IamUser?> GetUserAsync(string userName, CancellationToken cancellationToken);

    Task<IamUser> CreateUserAsync(
        string userName,
        string? tenantId,
        IReadOnlyList<string>? attachedPolicies,
        string? inlinePolicyJson,
        ConsoleUserRole? consoleRole,
        string? consolePassword,
        CancellationToken cancellationToken);

    Task<IamUser> UpdateUserPoliciesAsync(
        string userName,
        IReadOnlyList<string>? attachedPolicies,
        string? inlinePolicyJson,
        CancellationToken cancellationToken);

    Task DeleteUserAsync(string userName, CancellationToken cancellationToken);

    Task<AccessKeySecretResult> CreateUserAccessKeyAsync(
        string userName,
        string? accessKey,
        string? policyJson,
        CancellationToken cancellationToken);

    Task<AccessKeySecretResult> CreateTenantAccessKeyAsync(
        string? accessKey,
        string? policyJson,
        string? tenantId,
        string? userName,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<IamRole>> ListRolesAsync(string? tenantId, CancellationToken cancellationToken);

    Task<IamRole?> GetRoleAsync(string roleName, CancellationToken cancellationToken);

    Task<IamRole?> GetRoleByArnAsync(string roleArn, CancellationToken cancellationToken);

    Task<IamRole> CreateRoleAsync(
        string roleName,
        string assumeRolePolicyJson,
        string? tenantId,
        IReadOnlyList<string>? attachedPolicies,
        string? inlinePolicyJson,
        int maxSessionDurationSeconds,
        CancellationToken cancellationToken);

    Task DeleteRoleAsync(string roleName, CancellationToken cancellationToken);

    Task<IReadOnlyList<IamPolicy>> ListPoliciesAsync(string? tenantId, CancellationToken cancellationToken);

    Task<IamPolicy?> GetIamPolicyAsync(string policyName, CancellationToken cancellationToken);

    Task<IamPolicy> PutIamPolicyAsync(
        string policyName,
        string policyJson,
        string? tenantId,
        string? description,
        CancellationToken cancellationToken);

    Task DeleteIamPolicyAsync(string policyName, CancellationToken cancellationToken);

    Task<StsSessionCredential> CreateStsSessionAsync(
        StsSessionCredential session,
        CancellationToken cancellationToken);

    Task<StsSessionCredential?> GetStsSessionAsync(
        string accessKeyId,
        CancellationToken cancellationToken);

    Task<AccessKeyRotationResult> RotateAccessKeyAsync(
        string accessKey,
        bool disableOldKey,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ResolveEffectivePoliciesAsync(
        AccessKeyCredential credential,
        CancellationToken cancellationToken);

    Task<IamUser?> AuthenticateConsoleUserAsync(
        string userName,
        string password,
        CancellationToken cancellationToken);

    Task<string?> GetBucketTenantAsync(string bucketName, CancellationToken cancellationToken);

    Task SetBucketTenantAsync(string bucketName, string? tenantId, CancellationToken cancellationToken);
}
