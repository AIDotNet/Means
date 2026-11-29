using Means.Core;
using Means.Protocol.S3;
using Means.Security;

namespace Means.Endpoints.S3;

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
    private AccessKeyCredential? _credential;
    private bool _credentialResolved;
    private IReadOnlyList<string>? _effectivePolicies;

    public string? CurrentTenantId => _credential?.TenantId;

    /// <summary>
    /// Authorizes one action and returns the authenticated access key, or null when anonymous.
    /// </summary>
    public async Task<string?> AuthorizeAsync(
        HttpContext context,
        string action,
        string? bucketName,
        string? key,
        bool requireAuthenticated,
        CancellationToken cancellationToken)
    {
        var auth = await VerifyAsync(context, cancellationToken);
        if (auth.IsSigned && !auth.IsAuthenticated)
        {
            throw new MeansException(auth.ErrorCode ?? MeansErrorCodes.AccessDenied, auth.ErrorMessage ?? "Access denied.", 403);
        }

        AccessKeyCredential? credential = null;
        if (auth.IsAuthenticated && !string.IsNullOrEmpty(auth.AccessKey))
        {
            credential = await ResolveCredentialAsync(auth.AccessKey, cancellationToken);
        }

        var evaluationContext = BuildEvaluationContext(context, auth, credential);

        if (credential is not null && !string.IsNullOrWhiteSpace(credential.TenantId) && bucketName is not null)
        {
            var bucket = await objectStore.GetBucketAsync(bucketName, cancellationToken);
            if (bucket is not null && !string.Equals(bucket.TenantId, credential.TenantId, StringComparison.Ordinal))
            {
                throw new MeansException(MeansErrorCodes.AccessDenied, "Access denied across tenant boundaries.", 403);
            }
        }

        if (credential is not null && !string.IsNullOrEmpty(auth.AccessKey))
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
                        auth.AccessKey,
                        PolicyPrincipalMode.AccessKey,
                        evaluationContext);
                    if (policyResult == PolicyDecision.Deny)
                    {
                        throw new MeansException(MeansErrorCodes.AccessDenied, "Access denied by IAM policy.", 403);
                    }

                    if (policyResult == PolicyDecision.Allow)
                    {
                        identityDecision = PolicyDecision.Allow;
                    }
                }

                if (identityDecision != PolicyDecision.Allow)
                {
                    throw new MeansException(MeansErrorCodes.AccessDenied, "Access denied by IAM policy.", 403);
                }
            }

            if (!string.IsNullOrWhiteSpace(credential.SessionPolicyJson))
            {
                var sessionDecision = policyEvaluator.Evaluate(
                    credential.SessionPolicyJson,
                    action,
                    bucketName,
                    key,
                    auth.AccessKey,
                    PolicyPrincipalMode.AccessKey,
                    evaluationContext);
                if (sessionDecision != PolicyDecision.Allow)
                {
                    throw new MeansException(MeansErrorCodes.AccessDenied, "Access denied by STS session policy.", 403);
                }
            }
        }

        if (bucketName is null)
        {
            if (!auth.IsAuthenticated)
            {
                throw new MeansException(MeansErrorCodes.AccessDenied, "Authentication is required.", 403);
            }

            return auth.AccessKey;
        }

        var policy = await policies.GetPolicyAsync(bucketName, cancellationToken);
        var decision = policyEvaluator.Evaluate(
            policy,
            action,
            bucketName,
            key,
            auth.AccessKey,
            PolicyPrincipalMode.Bucket,
            evaluationContext);
        if (decision == PolicyDecision.Deny)
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Access denied by bucket policy.", 403);
        }

        if (!auth.IsAuthenticated && (requireAuthenticated || decision != PolicyDecision.Allow))
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Authentication is required.", 403);
        }

        return auth.AccessKey;
    }

    public async Task RequireAuthenticatedAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var auth = await VerifyAsync(context, cancellationToken);
        if (!auth.IsAuthenticated)
        {
            throw new MeansException(auth.ErrorCode ?? MeansErrorCodes.AccessDenied, auth.ErrorMessage ?? "Authentication is required.", 403);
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
        SigV4AuthResult auth,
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
            UserName: credential?.UserName ?? auth.AccessKey,
            Prefix: context.Request.Query["prefix"].FirstOrDefault(),
            CannedAcl: context.Request.Headers["x-amz-acl"].FirstOrDefault(),
            ServerSideEncryption: context.Request.Headers["x-amz-server-side-encryption"].FirstOrDefault(),
            TenantId: credential?.TenantId);
    }

    private async Task<SigV4AuthResult> VerifyAsync(HttpContext context, CancellationToken cancellationToken)
    {
        return _auth ??= await verifier.VerifyAsync(context.Request, accessKeys.GetCredentialAsync, cancellationToken);
    }

    private async Task<AccessKeyCredential?> ResolveCredentialAsync(string accessKey, CancellationToken cancellationToken)
    {
        if (!_credentialResolved)
        {
            _credential = await accessKeys.GetCredentialAsync(accessKey, cancellationToken);
            _credentialResolved = true;
        }

        return _credential;
    }

    private async Task<IReadOnlyList<string>> ResolveEffectivePoliciesAsync(
        AccessKeyCredential credential,
        CancellationToken cancellationToken)
    {
        return _effectivePolicies ??= await iamStore.ResolveEffectivePoliciesAsync(credential, cancellationToken);
    }
}
