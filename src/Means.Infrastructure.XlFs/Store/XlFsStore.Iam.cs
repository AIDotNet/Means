using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Means.Core;

namespace Means.Infrastructure.XlFs;

public sealed partial class XlFsStore
{
    private const int ConsolePasswordIterations = 100_000;

    public async Task<IReadOnlyList<IamTenant>> ListTenantsAsync(CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.IamTenantPrefix, cancellationToken);
        return rows.Select(row => Deserialize<IamTenant>(row.Value))
            .OrderBy(tenant => tenant.TenantId, StringComparer.Ordinal)
            .ToArray();
    }

    public async Task<IamTenant?> GetTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var id = NormalizeIdentifier(tenantId, "TenantId");
        return await Db.GetJsonAsync<IamTenant>(Keys.IamTenant(id), cancellationToken);
    }

    public async Task<IamTenant> CreateTenantAsync(
        string tenantId,
        string name,
        string? description,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var id = NormalizeIdentifier(tenantId, "TenantId");
        var displayName = string.IsNullOrWhiteSpace(name) ? id : name.Trim();
        if (await Db.GetAsync(Keys.IamTenant(id), cancellationToken) is not null)
        {
            throw new MeansException(MeansErrorCodes.EntityAlreadyExists, $"Tenant '{id}' already exists.", 409);
        }

        var now = DateTimeOffset.UtcNow;
        var tenant = new IamTenant(
            id,
            displayName,
            Enabled: true,
            CreatedAt: now,
            UpdatedAt: now,
            Description: string.IsNullOrWhiteSpace(description) ? null : description.Trim());
        await Db.PutJsonAsync(Keys.IamTenant(id), tenant, cancellationToken);
        return tenant;
    }

    public async Task DeleteTenantAsync(string tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var id = NormalizeIdentifier(tenantId, "TenantId");
        if (await Db.GetAsync(Keys.IamTenant(id), cancellationToken) is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchEntity, $"Tenant '{id}' does not exist.", 404);
        }

        await Db.PutBatchAsync([new LogDbMutation(Keys.IamTenant(id), null, true)], cancellationToken);
    }

    public async Task<IReadOnlyList<IamUser>> ListUsersAsync(string? tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.IamUserPrefix, cancellationToken);
        var users = rows.Select(row => Deserialize<IamUser>(row.Value));
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            var normalizedTenant = tenantId.Trim();
            users = users.Where(user => string.Equals(user.TenantId, normalizedTenant, StringComparison.Ordinal));
        }

        return users.OrderBy(user => user.UserName, StringComparer.Ordinal).ToArray();
    }

    public async Task<IamUser?> GetUserAsync(string userName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(userName, "UserName");
        return await Db.GetJsonAsync<IamUser>(Keys.IamUser(name), cancellationToken);
    }

    public async Task<IamUser> CreateUserAsync(
        string userName,
        string? tenantId,
        IReadOnlyList<string>? attachedPolicies,
        string? inlinePolicyJson,
        ConsoleUserRole? consoleRole,
        string? consolePassword,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(userName, "UserName");
        if (await Db.GetAsync(Keys.IamUser(name), cancellationToken) is not null)
        {
            throw new MeansException(MeansErrorCodes.EntityAlreadyExists, $"IAM user '{name}' already exists.", 409);
        }

        var normalizedTenant = await ValidateOptionalTenantAsync(tenantId, cancellationToken);
        var normalizedPolicies = await ValidateAttachedPoliciesAsync(attachedPolicies, cancellationToken);
        var normalizedInline = ValidateOptionalIamPolicyJson(inlinePolicyJson);
        string? passwordHash = null;
        if (!string.IsNullOrWhiteSpace(consolePassword))
        {
            passwordHash = HashConsolePassword(consolePassword);
            consoleRole ??= ConsoleUserRole.ReadOnly;
        }

        var user = new IamUser(
            UserName: name,
            Arn: BuildUserArn(name, normalizedTenant),
            Enabled: true,
            CreatedAt: DateTimeOffset.UtcNow,
            TenantId: normalizedTenant,
            AttachedPolicies: normalizedPolicies,
            InlinePolicyJson: normalizedInline,
            AccessKeys: [],
            ConsoleRole: consoleRole,
            ConsolePasswordHash: passwordHash);
        await Db.PutJsonAsync(Keys.IamUser(name), user, cancellationToken);
        return user;
    }

    public async Task<IamUser> UpdateUserPoliciesAsync(
        string userName,
        IReadOnlyList<string>? attachedPolicies,
        string? inlinePolicyJson,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(userName, "UserName");
        var existing = await Db.GetJsonAsync<IamUser>(Keys.IamUser(name), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{name}' does not exist.", 404);
        var normalizedPolicies = attachedPolicies is null
            ? existing.AttachedPolicies ?? []
            : await ValidateAttachedPoliciesAsync(attachedPolicies, cancellationToken);
        var normalizedInline = inlinePolicyJson is null
            ? existing.InlinePolicyJson
            : ValidateOptionalIamPolicyJson(inlinePolicyJson);
        var updated = existing with
        {
            AttachedPolicies = normalizedPolicies,
            InlinePolicyJson = normalizedInline
        };
        await Db.PutJsonAsync(Keys.IamUser(name), updated, cancellationToken);
        return updated;
    }

    public async Task DeleteUserAsync(string userName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(userName, "UserName");
        var existing = await Db.GetJsonAsync<IamUser>(Keys.IamUser(name), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{name}' does not exist.", 404);

        var mutations = new List<LogDbMutation>
        {
            new(Keys.IamUser(name), null, true)
        };
        foreach (var accessKey in existing.AccessKeys ?? [])
        {
            mutations.Add(new LogDbMutation(Keys.AccessKey(accessKey), null, true));
        }

        await Db.PutBatchAsync(mutations, cancellationToken);
    }

    public async Task<AccessKeySecretResult> CreateUserAccessKeyAsync(
        string userName,
        string? accessKey,
        string? policyJson,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(userName, "UserName");
        var user = await Db.GetJsonAsync<IamUser>(Keys.IamUser(name), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{name}' does not exist.", 404);
        return await CreateTenantAccessKeyAsync(accessKey, policyJson, user.TenantId, user.UserName, cancellationToken);
    }

    public async Task<AccessKeySecretResult> CreateTenantAccessKeyAsync(
        string? accessKey,
        string? policyJson,
        string? tenantId,
        string? userName,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var key = string.IsNullOrWhiteSpace(accessKey) ? "AKIA" + RandomUpperAlphanumeric(16) : accessKey.Trim();
        if (await Db.GetAsync(Keys.AccessKey(key), cancellationToken) is not null)
        {
            throw new MeansException(MeansErrorCodes.EntityAlreadyExists, "Access key already exists.", 409);
        }

        var normalizedTenant = await ValidateOptionalTenantAsync(tenantId, cancellationToken);
        IamUser? user = null;
        if (!string.IsNullOrWhiteSpace(userName))
        {
            var normalizedUser = NormalizeIdentifier(userName, "UserName");
            user = await Db.GetJsonAsync<IamUser>(Keys.IamUser(normalizedUser), cancellationToken)
                ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{normalizedUser}' does not exist.", 404);
            normalizedTenant ??= user.TenantId;
        }

        var normalizedPolicy = ValidateOptionalIamPolicyJson(policyJson);
        var secret = RandomHex(32);
        var createdAt = DateTimeOffset.UtcNow;
        var record = new XlAccessKeyRecord(key, secret, true, createdAt, normalizedPolicy, normalizedTenant, user?.UserName);

        var mutations = new List<LogDbMutation>
        {
            new(Keys.AccessKey(key), Serialize(record), false)
        };
        if (user is not null)
        {
            var keys = (user.AccessKeys ?? []).Append(key).Distinct(StringComparer.Ordinal).ToArray();
            mutations.Add(new LogDbMutation(Keys.IamUser(user.UserName), Serialize(user with { AccessKeys = keys }), false));
        }

        await Db.PutBatchAsync(mutations, cancellationToken);
        return new AccessKeySecretResult(
            key,
            secret,
            true,
            createdAt,
            HasPolicy: normalizedPolicy is not null,
            TenantId: normalizedTenant,
            UserName: user?.UserName);
    }

    public async Task<IReadOnlyList<IamRole>> ListRolesAsync(string? tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.IamRolePrefix, cancellationToken);
        var roles = rows.Select(row => Deserialize<IamRole>(row.Value));
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            var normalizedTenant = tenantId.Trim();
            roles = roles.Where(role => string.Equals(role.TenantId, normalizedTenant, StringComparison.Ordinal));
        }

        return roles.OrderBy(role => role.RoleName, StringComparer.Ordinal).ToArray();
    }

    public async Task<IamRole?> GetRoleAsync(string roleName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(roleName, "RoleName");
        return await Db.GetJsonAsync<IamRole>(Keys.IamRole(name), cancellationToken);
    }

    public async Task<IamRole?> GetRoleByArnAsync(string roleArn, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(roleArn))
        {
            return null;
        }

        var trimmed = roleArn.Trim();
        var marker = ":role/";
        var idx = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0)
        {
            var roleName = trimmed[(idx + marker.Length)..].Trim('/');
            if (!string.IsNullOrWhiteSpace(roleName))
            {
                var direct = await Db.GetJsonAsync<IamRole>(Keys.IamRole(roleName), cancellationToken);
                if (direct is not null && string.Equals(direct.Arn, trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return direct;
                }
            }
        }

        var rows = await Db.ScanAllPrefixAsync(Keys.IamRolePrefix, cancellationToken);
        return rows.Select(row => Deserialize<IamRole>(row.Value))
            .FirstOrDefault(role => string.Equals(role.Arn, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IamRole> CreateRoleAsync(
        string roleName,
        string assumeRolePolicyJson,
        string? tenantId,
        IReadOnlyList<string>? attachedPolicies,
        string? inlinePolicyJson,
        int maxSessionDurationSeconds,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(roleName, "RoleName");
        if (await Db.GetAsync(Keys.IamRole(name), cancellationToken) is not null)
        {
            throw new MeansException(MeansErrorCodes.EntityAlreadyExists, $"IAM role '{name}' already exists.", 409);
        }

        var trustPolicy = ValidateRequiredIamPolicyJson(assumeRolePolicyJson, "AssumeRolePolicyJson");
        var normalizedTenant = await ValidateOptionalTenantAsync(tenantId, cancellationToken);
        var normalizedPolicies = await ValidateAttachedPoliciesAsync(attachedPolicies, cancellationToken);
        var normalizedInline = ValidateOptionalIamPolicyJson(inlinePolicyJson);
        var maxDuration = maxSessionDurationSeconds <= 0 ? 3600 : Math.Clamp(maxSessionDurationSeconds, 60, 43_200);

        var role = new IamRole(
            RoleName: name,
            Arn: BuildRoleArn(name, normalizedTenant),
            AssumeRolePolicyJson: trustPolicy,
            Enabled: true,
            CreatedAt: DateTimeOffset.UtcNow,
            TenantId: normalizedTenant,
            AttachedPolicies: normalizedPolicies,
            InlinePolicyJson: normalizedInline,
            MaxSessionDurationSeconds: maxDuration);
        await Db.PutJsonAsync(Keys.IamRole(name), role, cancellationToken);
        return role;
    }

    public async Task DeleteRoleAsync(string roleName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(roleName, "RoleName");
        if (await Db.GetAsync(Keys.IamRole(name), cancellationToken) is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM role '{name}' does not exist.", 404);
        }

        await Db.PutBatchAsync([new LogDbMutation(Keys.IamRole(name), null, true)], cancellationToken);
    }

    public async Task<IReadOnlyList<IamPolicy>> ListPoliciesAsync(string? tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var rows = await Db.ScanAllPrefixAsync(Keys.IamPolicyPrefix, cancellationToken);
        var policies = rows.Select(row => Deserialize<IamPolicy>(row.Value));
        if (!string.IsNullOrWhiteSpace(tenantId))
        {
            var normalizedTenant = tenantId.Trim();
            policies = policies.Where(policy => string.Equals(policy.TenantId, normalizedTenant, StringComparison.Ordinal));
        }

        return policies.OrderBy(policy => policy.PolicyName, StringComparer.Ordinal).ToArray();
    }

    public async Task<IamPolicy?> GetIamPolicyAsync(string policyName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(policyName, "PolicyName");
        return await Db.GetJsonAsync<IamPolicy>(Keys.IamPolicy(name), cancellationToken);
    }

    public async Task<IamPolicy> PutIamPolicyAsync(
        string policyName,
        string policyJson,
        string? tenantId,
        string? description,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(policyName, "PolicyName");
        var normalizedJson = ValidateRequiredIamPolicyJson(policyJson, "PolicyJson");
        var normalizedTenant = await ValidateOptionalTenantAsync(tenantId, cancellationToken);
        var existing = await Db.GetJsonAsync<IamPolicy>(Keys.IamPolicy(name), cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var policy = new IamPolicy(
            PolicyName: name,
            Arn: BuildPolicyArn(name, normalizedTenant),
            PolicyJson: normalizedJson,
            CreatedAt: existing?.CreatedAt ?? now,
            UpdatedAt: now,
            TenantId: normalizedTenant ?? existing?.TenantId,
            Description: string.IsNullOrWhiteSpace(description) ? existing?.Description : description.Trim());
        await Db.PutJsonAsync(Keys.IamPolicy(name), policy, cancellationToken);
        return policy;
    }

    public async Task DeleteIamPolicyAsync(string policyName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var name = NormalizeIdentifier(policyName, "PolicyName");
        if (await Db.GetAsync(Keys.IamPolicy(name), cancellationToken) is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM policy '{name}' does not exist.", 404);
        }

        await Db.PutBatchAsync([new LogDbMutation(Keys.IamPolicy(name), null, true)], cancellationToken);
    }

    public async Task<StsSessionCredential> CreateStsSessionAsync(
        StsSessionCredential session,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        await Db.PutJsonAsync(Keys.StsSession(session.AccessKeyId), session, cancellationToken);
        return session;
    }

    public async Task<StsSessionCredential?> GetStsSessionAsync(
        string accessKeyId,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        return await Db.GetJsonAsync<StsSessionCredential>(Keys.StsSession(accessKeyId), cancellationToken);
    }

    public async Task<AccessKeyRotationResult> RotateAccessKeyAsync(
        string accessKey,
        bool disableOldKey,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var oldKey = accessKey.Trim();
        var existing = await Db.GetJsonAsync<XlAccessKeyRecord>(Keys.AccessKey(oldKey), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, "Access key does not exist.", 404);

        var newKeyId = "means_" + RandomHex(10);
        var newSecret = RandomHex(32);
        var rotatedAt = DateTimeOffset.UtcNow;
        var replacement = new XlAccessKeyRecord(
            newKeyId,
            newSecret,
            Enabled: true,
            CreatedAt: rotatedAt,
            PolicyJson: existing.PolicyJson,
            TenantId: existing.TenantId,
            UserName: existing.UserName);

        var mutations = new List<LogDbMutation>
        {
            new(Keys.AccessKey(newKeyId), Serialize(replacement), false)
        };

        if (disableOldKey && existing.Enabled)
        {
            mutations.Add(new LogDbMutation(Keys.AccessKey(oldKey), Serialize(existing with { Enabled = false }), false));
        }

        if (!string.IsNullOrWhiteSpace(existing.UserName))
        {
            var user = await Db.GetJsonAsync<IamUser>(Keys.IamUser(existing.UserName), cancellationToken);
            if (user is not null)
            {
                var updatedKeys = (user.AccessKeys ?? []).Append(newKeyId).Distinct(StringComparer.Ordinal).ToArray();
                mutations.Add(new LogDbMutation(Keys.IamUser(user.UserName), Serialize(user with { AccessKeys = updatedKeys }), false));
            }
        }

        await Db.PutBatchAsync(mutations, cancellationToken);

        await AppendAuditAsync(
            new AuditEntry(
                0,
                rotatedAt,
                existing.UserName ?? oldKey,
                "access-key.rotate",
                oldKey,
                "success",
                $"Rotated to {newKeyId}; oldKeyDisabled={disableOldKey}."),
            cancellationToken);

        var newKeyResult = new AccessKeySecretResult(
            newKeyId,
            newSecret,
            Enabled: true,
            CreatedAt: rotatedAt,
            HasPolicy: !string.IsNullOrWhiteSpace(replacement.PolicyJson),
            TenantId: replacement.TenantId,
            UserName: replacement.UserName);

        return new AccessKeyRotationResult(oldKey, disableOldKey, newKeyResult, rotatedAt);
    }

    public async Task<IReadOnlyList<string>> ResolveEffectivePoliciesAsync(
        AccessKeyCredential credential,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var policies = new List<string>();

        if (!string.IsNullOrWhiteSpace(credential.PolicyJson))
        {
            policies.Add(credential.PolicyJson);
        }

        if (credential.EffectivePolicies is { Count: > 0 })
        {
            foreach (var policy in credential.EffectivePolicies)
            {
                if (!string.IsNullOrWhiteSpace(policy))
                {
                    policies.Add(policy);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(credential.AssumedRoleName))
        {
            var role = await Db.GetJsonAsync<IamRole>(Keys.IamRole(credential.AssumedRoleName), cancellationToken);
            if (role is not null)
            {
                await AppendManagedAndInlinePoliciesAsync(role.AttachedPolicies, role.InlinePolicyJson, policies, cancellationToken);
            }
        }
        else if (!string.IsNullOrWhiteSpace(credential.UserName))
        {
            var user = await Db.GetJsonAsync<IamUser>(Keys.IamUser(credential.UserName), cancellationToken);
            if (user is not null)
            {
                await AppendManagedAndInlinePoliciesAsync(user.AttachedPolicies, user.InlinePolicyJson, policies, cancellationToken);
            }
        }

        return policies;
    }

    public async Task<IamUser?> AuthenticateConsoleUserAsync(
        string userName,
        string password,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrEmpty(password))
        {
            return null;
        }

        var user = await Db.GetJsonAsync<IamUser>(Keys.IamUser(userName.Trim()), cancellationToken);
        if (user is null
            || !user.Enabled
            || user.ConsoleRole is null
            || string.IsNullOrWhiteSpace(user.ConsolePasswordHash))
        {
            return null;
        }

        return VerifyConsolePassword(password, user.ConsolePasswordHash) ? user : null;
    }

    public async Task<string?> GetBucketTenantAsync(string bucketName, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var bucket = await Db.GetJsonAsync<XlBucketRecord>(Keys.Bucket(bucketName), cancellationToken);
        if (bucket is null)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(bucket.TenantId))
        {
            return bucket.TenantId;
        }

        var settings = await Db.GetJsonAsync<BucketSettings>(Keys.BucketSettings(bucketName), cancellationToken);
        return settings?.TenantId;
    }

    public async Task SetBucketTenantAsync(string bucketName, string? tenantId, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken);
        var bucket = await Db.GetJsonAsync<XlBucketRecord>(Keys.Bucket(bucketName), cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchBucket, "Bucket does not exist.", 404);
        var normalizedTenant = string.IsNullOrWhiteSpace(tenantId) ? null : tenantId.Trim();
        var mutations = new List<LogDbMutation>
        {
            new(Keys.Bucket(bucketName), Serialize(bucket with { TenantId = normalizedTenant }), false)
        };

        var settings = await Db.GetJsonAsync<BucketSettings>(Keys.BucketSettings(bucketName), cancellationToken);
        if (settings is not null)
        {
            mutations.Add(new LogDbMutation(
                Keys.BucketSettings(bucketName),
                Serialize(settings with { TenantId = normalizedTenant, UpdatedAt = DateTimeOffset.UtcNow }),
                false));
        }

        await Db.PutBatchAsync(mutations, cancellationToken);
    }

    private async Task AppendManagedAndInlinePoliciesAsync(
        IReadOnlyList<string>? attachedPolicyNames,
        string? inlinePolicyJson,
        List<string> target,
        CancellationToken cancellationToken)
    {
        if (attachedPolicyNames is not null)
        {
            foreach (var policyName in attachedPolicyNames)
            {
                if (string.IsNullOrWhiteSpace(policyName))
                {
                    continue;
                }

                var policy = await Db.GetJsonAsync<IamPolicy>(Keys.IamPolicy(policyName.Trim()), cancellationToken);
                if (policy is not null && !string.IsNullOrWhiteSpace(policy.PolicyJson))
                {
                    target.Add(policy.PolicyJson);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(inlinePolicyJson))
        {
            target.Add(inlinePolicyJson);
        }
    }

    private async Task<string?> ValidateOptionalTenantAsync(string? tenantId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return null;
        }

        var id = NormalizeIdentifier(tenantId, "TenantId");
        var tenant = await Db.GetJsonAsync<IamTenant>(Keys.IamTenant(id), cancellationToken);
        if (tenant is null)
        {
            throw new MeansException(MeansErrorCodes.NoSuchEntity, $"Tenant '{id}' does not exist.", 404);
        }

        if (!tenant.Enabled)
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, $"Tenant '{id}' is disabled.", 403);
        }

        return id;
    }

    private async Task<IReadOnlyList<string>> ValidateAttachedPoliciesAsync(
        IReadOnlyList<string>? policyNames,
        CancellationToken cancellationToken)
    {
        if (policyNames is null || policyNames.Count == 0)
        {
            return [];
        }

        var normalized = new List<string>(policyNames.Count);
        foreach (var rawName in policyNames)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                continue;
            }

            var name = NormalizeIdentifier(rawName, "PolicyName");
            if (await Db.GetAsync(Keys.IamPolicy(name), cancellationToken) is null)
            {
                throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM policy '{name}' does not exist.", 404);
            }

            if (!normalized.Contains(name, StringComparer.Ordinal))
            {
                normalized.Add(name);
            }
        }

        return normalized;
    }

    private static string NormalizeIdentifier(string value, string fieldName)
    {
        var trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length is < 1 or > 128)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"{fieldName} must be between 1 and 128 characters.", 400);
        }

        foreach (var ch in trimmed)
        {
            var valid = ch is >= 'a' and <= 'z'
                or >= 'A' and <= 'Z'
                or >= '0' and <= '9'
                or '-' or '_' or '.' or '@' or '+';
            if (!valid)
            {
                throw new MeansException(MeansErrorCodes.InvalidArgument, $"{fieldName} contains unsupported character '{ch}'.", 400);
            }
        }

        return trimmed;
    }

    private static string? ValidateOptionalIamPolicyJson(string? policyJson)
    {
        if (string.IsNullOrWhiteSpace(policyJson))
        {
            return null;
        }

        return ValidateRequiredIamPolicyJson(policyJson, "Policy");
    }

    private static string ValidateRequiredIamPolicyJson(string? policyJson, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(policyJson))
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"{fieldName} is required.", 400);
        }

        var trimmed = policyJson.Trim();
        try
        {
            using var _ = JsonDocument.Parse(trimmed);
            return trimmed;
        }
        catch (JsonException)
        {
            throw new MeansException(MeansErrorCodes.InvalidArgument, $"{fieldName} is not valid JSON.", 400);
        }
    }

    private static string BuildUserArn(string userName, string? tenantId)
    {
        var account = string.IsNullOrWhiteSpace(tenantId) ? "means" : tenantId;
        return $"arn:aws:iam::{account}:user/{userName}";
    }

    private static string BuildRoleArn(string roleName, string? tenantId)
    {
        var account = string.IsNullOrWhiteSpace(tenantId) ? "means" : tenantId;
        return $"arn:aws:iam::{account}:role/{roleName}";
    }

    private static string BuildPolicyArn(string policyName, string? tenantId)
    {
        var account = string.IsNullOrWhiteSpace(tenantId) ? "means" : tenantId;
        return $"arn:aws:iam::{account}:policy/{policyName}";
    }

    private static string RandomUpperAlphanumeric(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        Span<byte> bytes = stackalloc byte[length];
        RandomNumberGenerator.Fill(bytes);
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = alphabet[bytes[i] % alphabet.Length];
        }

        return new string(chars);
    }

    private static string HashConsolePassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            salt,
            ConsolePasswordIterations,
            HashAlgorithmName.SHA256,
            32);
        return $"pbkdf2-sha256${ConsolePasswordIterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyConsolePassword(string password, string encodedHash)
    {
        var parts = encodedHash.Split('$');
        if (parts.Length != 4
            || !string.Equals(parts[0], "pbkdf2-sha256", StringComparison.Ordinal)
            || !int.TryParse(parts[1], out var iterations)
            || iterations <= 0)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
