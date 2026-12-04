using System.Runtime.CompilerServices;
using Means.Core;
using Means.Protocol.S3;
using Means.Security;

namespace Means.Endpoints.S3;

internal readonly record struct S3Authorized(string? AccessKey);

internal readonly record struct S3AuthDenied(string ErrorCode, string Message, int StatusCode = 403);

/// <summary>
/// Non-boxing C# 15 union representing the outcome of S3 request authorization.
/// Enables hot-path callers such as batch <c>DeleteObjects</c> to handle per-key denials
/// without exception-driven control flow.
/// </summary>
[Union]
internal readonly struct S3AuthorizationOutcome : IUnion
{
    private readonly byte _tag;
    private readonly string? _first;
    private readonly string? _second;
    private readonly int _statusCode;

    public S3AuthorizationOutcome(S3Authorized value)
    {
        _tag = 1;
        _first = value.AccessKey;
        _second = null;
        _statusCode = 200;
    }

    public S3AuthorizationOutcome(S3AuthDenied value)
    {
        _tag = 2;
        _first = value.ErrorCode;
        _second = value.Message;
        _statusCode = value.StatusCode;
    }

    public object? Value => _tag switch
    {
        1 => new S3Authorized(_first),
        2 => new S3AuthDenied(_first!, _second!, _statusCode),
        _ => null
    };

    public bool HasValue => _tag != 0;

    public bool TryGetValue(out S3Authorized value)
    {
        value = _tag == 1 ? new S3Authorized(_first) : default;
        return _tag == 1;
    }

    public bool TryGetValue(out S3AuthDenied value)
    {
        value = _tag == 2 ? new S3AuthDenied(_first!, _second!, _statusCode) : default;
        return _tag == 2;
    }
}

internal readonly record struct UnresolvedCredential;
internal readonly record struct MissingCredential;
internal union CredentialLookupState(UnresolvedCredential, MissingCredential, AccessKeyCredential);

/// <summary>
/// Coordinates SigV4 authentication, tenant isolation, IAM/STS identity policies, and bucket policy
/// evaluation (with Condition context) for one S3 request.
/// Order: SigV4 -> tenant isolation -> IAM/access-key policies -> STS session policy -> bucket policy.
/// </summary>
internal sealed class S3RequestAuthorizer(
    IAccessKeyStore accessKeys,
    IIamStore iamStore,
    IObjectStore objectStore,
    IBucketPolicyRepository policies,
    BucketPolicyEvaluator policyEvaluator,
    SigV4RequestVerifier verifier)
{
    private SigV4AuthResult? _auth;
    private CredentialLookupState _credentialState = new UnresolvedCredential();
    private IReadOnlyList<string>? _effectivePolicies;

    public string? CurrentTenantId => _credentialState is AccessKeyCredential credential ? credential.TenantId : null;

    /// <summary>
    /// Authorizes one action and returns the authenticated access key, or null when anonymous.
    /// Throws <see cref="MeansException"/> when denied.
    /// </summary>
    public async Task<string?> AuthorizeAsync(
        HttpContext context,
        string action,
        string? bucketName,
        string? key,
        bool requireAuthenticated,
        CancellationToken cancellationToken)
    {
        var outcome = await EvaluateAuthorizationAsync(context, action, bucketName, key, requireAuthenticated, cancellationToken);
        return outcome switch
        {
            S3Authorized authorized => authorized.AccessKey,
            S3AuthDenied denied => throw new MeansException(denied.ErrorCode, denied.Message, denied.StatusCode)
        };
    }

    /// <summary>
    /// Evaluates authorization without throwing for expected policy/authentication denials.
    /// </summary>
    public async Task<S3AuthorizationOutcome> EvaluateAuthorizationAsync(
        HttpContext context,
        string action,
        string? bucketName,
        string? key,
        bool requireAuthenticated,
        CancellationToken cancellationToken)
    {
        var auth = await VerifyAsync(context, cancellationToken);
        string? authenticatedAccessKey;
        switch (auth)
        {
            case SigV4AuthFailure failure:
                return new S3AuthDenied(failure.ErrorCode, failure.ErrorMessage, 403);
            case SigV4Authenticated authenticated:
                authenticatedAccessKey = authenticated.AccessKey;
                break;
            case SigV4Anonymous:
                authenticatedAccessKey = null;
                break;
            default:
                return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Access denied.", 403);
        }

        AccessKeyCredential? credential = null;
        if (!string.IsNullOrEmpty(authenticatedAccessKey))
        {
            credential = await ResolveCredentialAsync(authenticatedAccessKey, cancellationToken);
        }

        var evaluationContext = BuildEvaluationContext(context, authenticatedAccessKey, credential);

        if (credential is not null && !string.IsNullOrWhiteSpace(credential.TenantId) && bucketName is not null)
        {
            var bucket = await objectStore.GetBucketAsync(bucketName, cancellationToken);
            if (bucket is not null && !string.Equals(bucket.TenantId, credential.TenantId, StringComparison.Ordinal))
            {
                return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Access denied across tenant boundaries.", 403);
            }
        }

        if (credential is not null && !string.IsNullOrEmpty(authenticatedAccessKey))
        {
            var effectivePolicies = await ResolveEffectivePoliciesAsync(credential, cancellationToken);
            if (effectivePolicies.Count > 0)
            {
                var identityDecision = PolicyDecision.Neutral;
                foreach (var policyDoc in effectivePolicies)
                {
                    var policyResult = policyEvaluator.Evaluate(
                        policyDoc,
                        action,
                        bucketName,
                        key,
                        authenticatedAccessKey,
                        PolicyPrincipalMode.AccessKey,
                        evaluationContext);
                    if (policyResult == PolicyDecision.Deny)
                    {
                        return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Access denied by IAM policy.", 403);
                    }

                    if (policyResult == PolicyDecision.Allow)
                    {
                        identityDecision = PolicyDecision.Allow;
                    }
                }

                if (identityDecision != PolicyDecision.Allow)
                {
                    return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Access denied by IAM policy.", 403);
                }
            }

            if (!string.IsNullOrWhiteSpace(credential.SessionPolicyJson))
            {
                var sessionDecision = policyEvaluator.Evaluate(
                    credential.SessionPolicyJson,
                    action,
                    bucketName,
                    key,
                    authenticatedAccessKey,
                    PolicyPrincipalMode.AccessKey,
                    evaluationContext);
                if (sessionDecision != PolicyDecision.Allow)
                {
                    return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Access denied by STS session policy.", 403);
                }
            }
        }

        if (bucketName is null)
        {
            if (authenticatedAccessKey is null)
            {
                return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Authentication is required.", 403);
            }

            return new S3Authorized(authenticatedAccessKey);
        }

        var policy = await policies.GetPolicyAsync(bucketName, cancellationToken);
        var decision = policyEvaluator.Evaluate(
            policy,
            action,
            bucketName,
            key,
            authenticatedAccessKey,
            PolicyPrincipalMode.Bucket,
            evaluationContext);
        if (decision == PolicyDecision.Deny)
        {
            return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Access denied by bucket policy.", 403);
        }

        if (authenticatedAccessKey is null && (requireAuthenticated || decision != PolicyDecision.Allow))
        {
            return new S3AuthDenied(MeansErrorCodes.AccessDenied, "Authentication is required.", 403);
        }

        return new S3Authorized(authenticatedAccessKey);
    }

    public async Task RequireAuthenticatedAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var auth = await VerifyAsync(context, cancellationToken);
        switch (auth)
        {
            case SigV4Authenticated:
                return;
            case SigV4AuthFailure failure:
                throw new MeansException(failure.ErrorCode, failure.ErrorMessage, 403);
            case SigV4Anonymous:
                throw new MeansException(MeansErrorCodes.AccessDenied, "Authentication is required.", 403);
        }
    }

    /// <summary>
    /// Reports whether the bucket policy grants the action to anonymous callers.
    /// ACL responses use this so a reported public-read grant reflects real access.
    /// </summary>
    public async Task<bool> IsAnonymousAllowedAsync(
        string action,
        string bucketName,
        string? key,
        CancellationToken cancellationToken)
    {
        var policy = await policies.GetPolicyAsync(bucketName, cancellationToken);
        return policyEvaluator.Evaluate(policy, action, bucketName, key, null) == PolicyDecision.Allow;
    }

    private static PolicyEvaluationContext BuildEvaluationContext(
        HttpContext context,
        string? accessKey,
        AccessKeyCredential? credential)
    {
        var resolvedIp = ClientIpResolver.Resolve(context);
        var sourceIp = string.Equals(resolvedIp, ClientIpResolver.UnknownClient, StringComparison.Ordinal)
            ? null
            : resolvedIp;
        return new PolicyEvaluationContext(
            SourceIp: sourceIp,
            SecureTransport: context.Request.IsHttps,
            CurrentTime: DateTimeOffset.UtcNow,
            PrincipalArn: credential?.PrincipalArn,
            UserName: credential?.UserName ?? accessKey,
            Prefix: context.Request.Query["prefix"].FirstOrDefault(),
            CannedAcl: context.Request.Headers["x-amz-acl"].FirstOrDefault(),
            ServerSideEncryption: context.Request.Headers["x-amz-server-side-encryption"].FirstOrDefault(),
            TenantId: credential?.TenantId);
    }

    private async Task<SigV4AuthResult> VerifyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        return _auth ??= await verifier.VerifyAsync(context.Request, ResolveCredentialAsync, cancellationToken);
    }

    private async Task<AccessKeyCredential?> ResolveCredentialAsync(string accessKey, CancellationToken cancellationToken)
    {
        switch (_credentialState)
        {
            case AccessKeyCredential resolved when string.Equals(resolved.AccessKey, accessKey, StringComparison.Ordinal):
                return resolved;
            case MissingCredential:
                return null;
            default:
                var fetched = await accessKeys.GetCredentialAsync(accessKey, cancellationToken);
                _credentialState = fetched is not null ? fetched : new MissingCredential();
                return fetched;
        }
    }

    private async Task<IReadOnlyList<string>> ResolveEffectivePoliciesAsync(
        AccessKeyCredential credential,
        CancellationToken cancellationToken)
    {
        return _effectivePolicies ??= await iamStore.ResolveEffectivePoliciesAsync(credential, cancellationToken);
    }
}
