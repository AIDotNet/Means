using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Means.Core;
using Means.Protocol.S3;
using Means.Security;
using Means.Serialization;

namespace Means.Endpoints.Iam;

/// <summary>
/// SigV4-authenticated IAM management REST endpoints at <c>/api/iam/...</c>.
/// </summary>
public static class IamEndpointRouteBuilderExtensions
{
    private static readonly string[] AllowedIamServices = ["iam", "s3"];

    public static IEndpointRouteBuilder MapMeansIamApi(this IEndpointRouteBuilder endpoints)
    {
        var iam = endpoints.MapGroup("/api/iam");

        iam.MapGet("/users", ListUsersAsync);
        iam.MapPost("/users", CreateUserAsync);
        iam.MapGet("/users/{userName}", GetUserAsync);
        iam.MapDelete("/users/{userName}", DeleteUserAsync);
        iam.MapPost("/users/{userName}/access-keys", CreateUserAccessKeyAsync);

        iam.MapGet("/roles", ListRolesAsync);
        iam.MapPost("/roles", CreateRoleAsync);
        iam.MapGet("/roles/{roleName}", GetRoleAsync);
        iam.MapDelete("/roles/{roleName}", DeleteRoleAsync);

        iam.MapGet("/policies", ListPoliciesAsync);
        iam.MapGet("/policies/{policyName}", GetPolicyAsync);
        iam.MapPut("/policies/{policyName}", PutPolicyAsync);
        iam.MapDelete("/policies/{policyName}", DeletePolicyAsync);

        iam.MapPost("/access-keys/{accessKey}/rotate", RotateAccessKeyAsync);

        iam.MapGet("/tenants", ListTenantsAsync);
        iam.MapPost("/tenants", CreateTenantAsync);
        iam.MapDelete("/tenants/{tenantId}", DeleteTenantAsync);

        return endpoints;
    }

    private static async Task<IResult> ListUsersAsync(
        HttpContext context,
        string? tenantId,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:ListUsers", "arn:aws:iam::means:user/*", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var effectiveTenant = ResolveEffectiveTenantScope(caller, tenantId);
        var users = await iamStore.ListUsersAsync(effectiveTenant, cancellationToken);
        return Results.Ok(users.Select(IamUserDto.From).ToArray());
    }

    private static async Task<IResult> CreateUserAsync(
        HttpContext context,
        CreateIamUserRequest request,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:CreateUser", $"arn:aws:iam::means:user/{request.UserName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var effectiveTenant = ResolveEffectiveTenantScope(caller, request.TenantId);
        var created = await iamStore.CreateUserAsync(
            request.UserName,
            effectiveTenant,
            request.EffectiveAttachedPolicies,
            request.InlinePolicyJson,
            request.ConsoleRole,
            request.ConsolePassword,
            cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.user.create", created.UserName, "success", created.TenantId, cancellationToken);
        return Results.Created($"/api/iam/users/{created.UserName}", IamUserDto.From(created));
    }

    private static async Task<IResult> GetUserAsync(
        HttpContext context,
        string userName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:GetUser", $"arn:aws:iam::means:user/{userName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var user = await iamStore.GetUserAsync(userName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{userName}' does not exist.", 404);
        EnsureTenantAccess(caller, user.TenantId);
        return Results.Ok(IamUserDto.From(user));
    }

    private static async Task<IResult> DeleteUserAsync(
        HttpContext context,
        string userName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:DeleteUser", $"arn:aws:iam::means:user/{userName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var user = await iamStore.GetUserAsync(userName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{userName}' does not exist.", 404);
        EnsureTenantAccess(caller, user.TenantId);
        await iamStore.DeleteUserAsync(userName, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.user.delete", userName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateUserAccessKeyAsync(
        HttpContext context,
        string userName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var request = await ReadOptionalJsonAsync(context, MeansJsonContext.Default.CreateUserAccessKeyRequest, cancellationToken);
        var caller = await AuthorizeAsync(context, "iam:CreateAccessKey", $"arn:aws:iam::means:user/{userName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var user = await iamStore.GetUserAsync(userName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM user '{userName}' does not exist.", 404);
        EnsureTenantAccess(caller, user.TenantId);
        var created = await iamStore.CreateUserAccessKeyAsync(userName, request?.AccessKey, request?.PolicyJson, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.access-key.create", created.AccessKey, "success", $"User={userName}", cancellationToken);
        return Results.Created($"/api/iam/users/{userName}/access-keys/{created.AccessKey}", created);
    }

    private static async Task<IResult> ListRolesAsync(
        HttpContext context,
        string? tenantId,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:ListRoles", "arn:aws:iam::means:role/*", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var effectiveTenant = ResolveEffectiveTenantScope(caller, tenantId);
        return Results.Ok(await iamStore.ListRolesAsync(effectiveTenant, cancellationToken));
    }

    private static async Task<IResult> CreateRoleAsync(
        HttpContext context,
        CreateIamRoleRequest request,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:CreateRole", $"arn:aws:iam::means:role/{request.RoleName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var effectiveTenant = ResolveEffectiveTenantScope(caller, request.TenantId);
        var created = await iamStore.CreateRoleAsync(
            request.RoleName,
            request.EffectiveAssumeRolePolicyJson,
            effectiveTenant,
            request.EffectiveAttachedPolicies,
            request.InlinePolicyJson,
            request.MaxSessionDurationSeconds ?? 3600,
            cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.role.create", created.RoleName, "success", created.TenantId, cancellationToken);
        return Results.Created($"/api/iam/roles/{created.RoleName}", created);
    }

    private static async Task<IResult> GetRoleAsync(
        HttpContext context,
        string roleName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:GetRole", $"arn:aws:iam::means:role/{roleName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var role = await iamStore.GetRoleAsync(roleName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM role '{roleName}' does not exist.", 404);
        EnsureTenantAccess(caller, role.TenantId);
        return Results.Ok(role);
    }

    private static async Task<IResult> DeleteRoleAsync(
        HttpContext context,
        string roleName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:DeleteRole", $"arn:aws:iam::means:role/{roleName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var role = await iamStore.GetRoleAsync(roleName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM role '{roleName}' does not exist.", 404);
        EnsureTenantAccess(caller, role.TenantId);
        await iamStore.DeleteRoleAsync(roleName, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.role.delete", roleName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> ListPoliciesAsync(
        HttpContext context,
        string? tenantId,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:ListPolicies", "arn:aws:iam::means:policy/*", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var effectiveTenant = ResolveEffectiveTenantScope(caller, tenantId);
        return Results.Ok(await iamStore.ListPoliciesAsync(effectiveTenant, cancellationToken));
    }

    private static async Task<IResult> GetPolicyAsync(
        HttpContext context,
        string policyName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:GetPolicy", $"arn:aws:iam::means:policy/{policyName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var policy = await iamStore.GetIamPolicyAsync(policyName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM policy '{policyName}' does not exist.", 404);
        EnsureTenantAccess(caller, policy.TenantId);
        return Results.Ok(policy);
    }

    private static async Task<IResult> PutPolicyAsync(
        HttpContext context,
        string policyName,
        PutIamPolicyRequest request,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:PutPolicy", $"arn:aws:iam::means:policy/{policyName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var effectiveTenant = ResolveEffectiveTenantScope(caller, request.TenantId);
        var saved = await iamStore.PutIamPolicyAsync(policyName, request.EffectivePolicyJson, effectiveTenant, request.Description, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.policy.put", saved.PolicyName, "success", saved.TenantId, cancellationToken);
        return Results.Ok(saved);
    }

    private static async Task<IResult> DeletePolicyAsync(
        HttpContext context,
        string policyName,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:DeletePolicy", $"arn:aws:iam::means:policy/{policyName}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var policy = await iamStore.GetIamPolicyAsync(policyName, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, $"IAM policy '{policyName}' does not exist.", 404);
        EnsureTenantAccess(caller, policy.TenantId);
        await iamStore.DeleteIamPolicyAsync(policyName, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.policy.delete", policyName, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> RotateAccessKeyAsync(
        HttpContext context,
        string accessKey,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var request = await ReadOptionalJsonAsync(context, MeansJsonContext.Default.RotateAccessKeyRequest, cancellationToken);
        var caller = await AuthorizeAsync(context, "iam:UpdateAccessKey", $"arn:aws:iam::means:access-key/{accessKey}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var target = await accessKeys.GetCredentialAsync(accessKey, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.NoSuchEntity, "Access key does not exist.", 404);
        EnsureTenantAccess(caller, target.TenantId);
        var result = await iamStore.RotateAccessKeyAsync(accessKey, request?.EffectiveDisableOldKey ?? true, cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> ListTenantsAsync(
        HttpContext context,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:ListTenants", "arn:aws:iam::means:tenant/*", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        var tenants = await iamStore.ListTenantsAsync(cancellationToken);
        if (!string.IsNullOrWhiteSpace(caller.TenantId))
        {
            tenants = tenants.Where(tenant => string.Equals(tenant.TenantId, caller.TenantId, StringComparison.Ordinal)).ToArray();
        }

        return Results.Ok(tenants);
    }

    private static async Task<IResult> CreateTenantAsync(
        HttpContext context,
        CreateIamTenantRequest request,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:CreateTenant", $"arn:aws:iam::means:tenant/{request.TenantId}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        if (!string.IsNullOrWhiteSpace(caller.TenantId))
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Tenant-scoped credentials cannot create tenants.", 403);
        }

        var created = await iamStore.CreateTenantAsync(request.TenantId, request.Name, request.Description, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.tenant.create", created.TenantId, "success", created.Name, cancellationToken);
        return Results.Created($"/api/iam/tenants/{created.TenantId}", created);
    }

    private static async Task<IResult> DeleteTenantAsync(
        HttpContext context,
        string tenantId,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var caller = await AuthorizeAsync(context, "iam:DeleteTenant", $"arn:aws:iam::means:tenant/{tenantId}", accessKeys, iamStore, policyEvaluator, verifier, cancellationToken);
        if (!string.IsNullOrWhiteSpace(caller.TenantId))
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Tenant-scoped credentials cannot delete tenants.", 403);
        }

        await iamStore.DeleteTenantAsync(tenantId, cancellationToken);
        await AppendAuditAsync(consoleStore, caller, "iam.tenant.delete", tenantId, "success", null, cancellationToken);
        return Results.NoContent();
    }

    private static async Task<AccessKeyCredential> AuthorizeAsync(
        HttpContext context,
        string action,
        string resourceArn,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var auth = await verifier.VerifyAsync(context.Request, accessKeys.GetCredentialAsync, AllowedIamServices, cancellationToken);
        var authenticatedAccessKey = auth switch
        {
            SigV4Authenticated authenticated => authenticated.AccessKey,
            SigV4AuthFailure failure => throw new MeansException(failure.ErrorCode, failure.ErrorMessage, StatusCodes.Status403Forbidden),
            SigV4Anonymous => throw new MeansException(MeansErrorCodes.AccessDenied, "SigV4 authentication is required.", StatusCodes.Status403Forbidden)
        };

        var credential = await accessKeys.GetCredentialAsync(authenticatedAccessKey, cancellationToken)
            ?? throw new MeansException(MeansErrorCodes.AccessDenied, "Unknown or disabled access key.", StatusCodes.Status403Forbidden);

        var ip = ClientIpResolver.Resolve(context);
        var evalContext = new PolicyEvaluationContext(
            SourceIp: ip == ClientIpResolver.UnknownClient ? null : ip,
            SecureTransport: context.Request.IsHttps,
            CurrentTime: DateTimeOffset.UtcNow,
            PrincipalArn: credential.PrincipalArn,
            UserName: credential.UserName ?? credential.AccessKey,
            TenantId: credential.TenantId);

        var policies = await iamStore.ResolveEffectivePoliciesAsync(credential, cancellationToken);
        if (policies.Count > 0)
        {
            var decision = PolicyDecision.Neutral;
            foreach (var policy in policies)
            {
                var result = policyEvaluator.EvaluateResourceArn(policy, action, resourceArn, credential.AccessKey, PolicyPrincipalMode.AccessKey, evalContext);
                if (result == PolicyDecision.Deny)
                {
                    throw new MeansException(MeansErrorCodes.AccessDenied, $"Access denied for action '{action}'.", StatusCodes.Status403Forbidden);
                }

                if (result == PolicyDecision.Allow)
                {
                    decision = PolicyDecision.Allow;
                }
            }

            if (decision != PolicyDecision.Allow)
            {
                throw new MeansException(MeansErrorCodes.AccessDenied, $"Access denied for action '{action}'.", StatusCodes.Status403Forbidden);
            }
        }

        if (!string.IsNullOrWhiteSpace(credential.SessionPolicyJson))
        {
            var sessionDecision = policyEvaluator.EvaluateResourceArn(
                credential.SessionPolicyJson,
                action,
                resourceArn,
                credential.AccessKey,
                PolicyPrincipalMode.AccessKey,
                evalContext);
            if (sessionDecision != PolicyDecision.Allow)
            {
                throw new MeansException(MeansErrorCodes.AccessDenied, $"Access denied by STS session policy for action '{action}'.", StatusCodes.Status403Forbidden);
            }
        }

        return credential;
    }

    private static string? ResolveEffectiveTenantScope(AccessKeyCredential caller, string? requestedTenantId)
    {
        if (string.IsNullOrWhiteSpace(caller.TenantId))
        {
            return string.IsNullOrWhiteSpace(requestedTenantId) ? null : requestedTenantId.Trim();
        }

        if (!string.IsNullOrWhiteSpace(requestedTenantId)
            && !string.Equals(requestedTenantId.Trim(), caller.TenantId, StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Cross-tenant IAM access is denied.", StatusCodes.Status403Forbidden);
        }

        return caller.TenantId;
    }

    private static void EnsureTenantAccess(AccessKeyCredential caller, string? resourceTenantId)
    {
        if (!string.IsNullOrWhiteSpace(caller.TenantId)
            && !string.Equals(caller.TenantId, resourceTenantId, StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Cross-tenant IAM access is denied.", StatusCodes.Status403Forbidden);
        }
    }

    internal static async Task<T?> ReadOptionalJsonAsync<T>(
        HttpContext context,
        JsonTypeInfo<T> typeInfo,
        CancellationToken cancellationToken) where T : class
    {
        if (context.Request.ContentLength is 0)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(context.Request.ContentType) && context.Request.ContentLength is null)
        {
            return null;
        }

        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        return JsonSerializer.Deserialize(body, typeInfo);
    }

    private static Task AppendAuditAsync(
        IConsoleStore consoleStore,
        AccessKeyCredential caller,
        string action,
        string resource,
        string status,
        string? message,
        CancellationToken cancellationToken)
    {
        return consoleStore.AppendAuditAsync(
            new AuditEntry(0, DateTimeOffset.UtcNow, caller.UserName ?? caller.AccessKey, action, resource, status, message),
            cancellationToken);
    }
}

public sealed record IamUserDto(
    string UserName,
    string Arn,
    bool Enabled,
    DateTimeOffset CreatedAt,
    string? TenantId,
    IReadOnlyList<string> AttachedPolicies,
    string? InlinePolicyJson,
    IReadOnlyList<string> AccessKeys,
    ConsoleUserRole? ConsoleRole)
{
    public static IamUserDto From(IamUser user)
    {
        return new IamUserDto(
            user.UserName,
            user.Arn,
            user.Enabled,
            user.CreatedAt,
            user.TenantId,
            user.AttachedPolicies ?? [],
            user.InlinePolicyJson,
            user.AccessKeys ?? [],
            user.ConsoleRole);
    }
}

public sealed record CreateIamTenantRequest(string TenantId, string Name, string? Description = null);

public sealed record CreateIamUserRequest(
    string UserName,
    string? TenantId = null,
    IReadOnlyList<string>? AttachedPolicies = null,
    string? InlinePolicyJson = null,
    ConsoleUserRole? ConsoleRole = null,
    string? ConsolePassword = null,
    IReadOnlyList<string>? Policies = null)
{
    public IReadOnlyList<string>? EffectiveAttachedPolicies => AttachedPolicies ?? Policies;
}

public sealed record CreateUserAccessKeyRequest(string? AccessKey = null, string? PolicyJson = null);

public sealed record CreateIamRoleRequest(
    string RoleName,
    string? AssumeRolePolicyJson = null,
    string? TenantId = null,
    IReadOnlyList<string>? AttachedPolicies = null,
    string? InlinePolicyJson = null,
    int? MaxSessionDurationSeconds = null,
    string? AssumeRolePolicyDocument = null,
    string? TrustPolicyJson = null,
    IReadOnlyList<string>? Policies = null)
{
    public string EffectiveAssumeRolePolicyJson =>
        AssumeRolePolicyJson ?? AssumeRolePolicyDocument ?? TrustPolicyJson ?? string.Empty;

    public IReadOnlyList<string>? EffectiveAttachedPolicies => AttachedPolicies ?? Policies;
}

public sealed record PutIamPolicyRequest(
    string? PolicyJson = null,
    string? TenantId = null,
    string? Description = null,
    string? Document = null,
    string? DocumentJson = null)
{
    public string EffectivePolicyJson => PolicyJson ?? Document ?? DocumentJson ?? string.Empty;
}

public sealed record RotateAccessKeyRequest(bool? DisableOldKey = null, bool? DeactivateOldKey = null)
{
    public bool EffectiveDisableOldKey => DisableOldKey ?? DeactivateOldKey ?? true;
}
