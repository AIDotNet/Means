using System.Globalization;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Means.Core;
using Means.Endpoints.S3;
using Means.Protocol.S3;
using Means.Security;

namespace Means.Endpoints.Sts;

internal closed record class StsAction;
internal sealed record AssumeRoleStsAction : StsAction;
internal sealed record GetSessionTokenStsAction : StsAction;
internal sealed record MissingStsAction : StsAction;
internal sealed record UnsupportedStsAction(string ActionName) : StsAction;

/// <summary>
/// AWS STS Query API endpoint supporting AssumeRole and GetSessionToken.
/// Mounted at <c>POST /sts</c> and also intercepts <c>POST /</c> when <c>Action=AssumeRole</c>
/// or <c>Action=GetSessionToken</c> is supplied in form or query parameters.
/// </summary>
public static class StsEndpointRouteBuilderExtensions
{
    private const string StsNamespace = "https://sts.amazonaws.com/doc/2011-06-15/";
    private static readonly string[] AllowedStsServices = ["sts", "s3"];

    public static IEndpointRouteBuilder MapMeansSts(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/sts", HandleStsAsync);
        endpoints.MapPost("/", HandleStsAsync);
        return endpoints;
    }

    internal static async Task<bool> TryHandleStsFromS3RootAsync(
        HttpContext context,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        if (!HttpMethods.IsPost(context.Request.Method))
        {
            return false;
        }

        var parameters = await ReadParametersAsync(context, cancellationToken);
        var parsedAction = ParseAction(parameters);
        if (parsedAction is not (AssumeRoleStsAction or GetSessionTokenStsAction))
        {
            return false;
        }

        await ExecuteStsAsync(
            context,
            parsedAction,
            parameters,
            accessKeys,
            iamStore,
            consoleStore,
            policyEvaluator,
            verifier,
            cancellationToken);
        return true;
    }

    private static async Task HandleStsAsync(
        HttpContext context,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var parameters = await ReadParametersAsync(context, cancellationToken);
        await ExecuteStsAsync(
            context,
            ParseAction(parameters),
            parameters,
            accessKeys,
            iamStore,
            consoleStore,
            policyEvaluator,
            verifier,
            cancellationToken);
    }

    private static StsAction ParseAction(Dictionary<string, string> parameters)
    {
        if (!parameters.TryGetValue("Action", out var action) || string.IsNullOrWhiteSpace(action))
        {
            return new MissingStsAction();
        }

        return action switch
        {
            "AssumeRole" => new AssumeRoleStsAction(),
            "GetSessionToken" => new GetSessionTokenStsAction(),
            _ => new UnsupportedStsAction(action)
        };
    }

    private static async Task ExecuteStsAsync(
        HttpContext context,
        StsAction action,
        Dictionary<string, string> parameters,
        IAccessKeyStore accessKeys,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        SigV4RequestVerifier verifier,
        CancellationToken cancellationToken)
    {
        var requestId = S3RequestIds.New();
        try
        {
            if (action is MissingStsAction)
            {
                await WriteStsErrorAsync(context, StatusCodes.Status400BadRequest, "MissingAction", "STS Action parameter is required.", requestId, cancellationToken);
                return;
            }

            var auth = await verifier.VerifyAsync(context.Request, accessKeys.GetCredentialAsync, AllowedStsServices, cancellationToken);
            string authenticatedAccessKey;
            switch (auth)
            {
                case SigV4Authenticated authenticated:
                    authenticatedAccessKey = authenticated.AccessKey;
                    break;
                case SigV4AuthFailure failure:
                    await WriteStsErrorAsync(context, StatusCodes.Status403Forbidden, failure.ErrorCode, failure.ErrorMessage, requestId, cancellationToken);
                    return;
                case SigV4Anonymous:
                default:
                    await WriteStsErrorAsync(context, StatusCodes.Status403Forbidden, MeansErrorCodes.AccessDenied, "Authentication is required.", requestId, cancellationToken);
                    return;
            }

            var caller = await accessKeys.GetCredentialAsync(authenticatedAccessKey, cancellationToken);
            if (caller is null || !caller.Enabled)
            {
                await WriteStsErrorAsync(context, StatusCodes.Status403Forbidden, MeansErrorCodes.AccessDenied, "Unknown or disabled access key.", requestId, cancellationToken);
                return;
            }

            await (action switch
            {
                AssumeRoleStsAction => HandleAssumeRoleAsync(context, parameters, caller, iamStore, consoleStore, policyEvaluator, requestId, cancellationToken),
                GetSessionTokenStsAction => HandleGetSessionTokenAsync(context, parameters, caller, iamStore, consoleStore, requestId, cancellationToken),
                MissingStsAction => WriteStsErrorAsync(context, StatusCodes.Status400BadRequest, "MissingAction", "STS Action parameter is required.", requestId, cancellationToken),
                UnsupportedStsAction unsupported => WriteStsErrorAsync(context, StatusCodes.Status400BadRequest, "InvalidAction", $"Unsupported STS action '{unsupported.ActionName}'.", requestId, cancellationToken)
            });
        }
        catch (MeansException ex)
        {
            await WriteStsErrorAsync(context, ex.StatusCode, ex.Code, ex.Message, requestId, cancellationToken);
        }
    }

    private static async Task HandleAssumeRoleAsync(
        HttpContext context,
        Dictionary<string, string> parameters,
        AccessKeyCredential caller,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        BucketPolicyEvaluator policyEvaluator,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (!parameters.TryGetValue("RoleArn", out var roleArn) || string.IsNullOrWhiteSpace(roleArn))
        {
            throw new MeansException(MeansErrorCodes.ValidationError, "RoleArn is required.", StatusCodes.Status400BadRequest);
        }

        if (!parameters.TryGetValue("RoleSessionName", out var roleSessionName)
            || roleSessionName.Trim().Length is < 2 or > 64)
        {
            throw new MeansException(MeansErrorCodes.ValidationError, "RoleSessionName must be between 2 and 64 characters.", StatusCodes.Status400BadRequest);
        }

        roleSessionName = roleSessionName.Trim();
        var durationSeconds = 3600;
        if (parameters.TryGetValue("DurationSeconds", out var durationText) && !string.IsNullOrWhiteSpace(durationText))
        {
            if (!int.TryParse(durationText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out durationSeconds)
                || durationSeconds <= 0
                || durationSeconds > 43_200)
            {
                throw new MeansException(MeansErrorCodes.ValidationError, "DurationSeconds must be between 1 and 43200.", StatusCodes.Status400BadRequest);
            }
        }

        string? inlinePolicy = null;
        if (parameters.TryGetValue("Policy", out var rawPolicy) && !string.IsNullOrWhiteSpace(rawPolicy))
        {
            try
            {
                using var _ = JsonDocument.Parse(rawPolicy);
                inlinePolicy = rawPolicy.Trim();
            }
            catch (JsonException)
            {
                throw new MeansException(MeansErrorCodes.ValidationError, "Inline session Policy is not valid JSON.", StatusCodes.Status400BadRequest);
            }
        }

        var role = await iamStore.GetRoleByArnAsync(roleArn.Trim(), cancellationToken);
        if (role is null || !role.Enabled)
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, $"Role '{roleArn}' cannot be assumed.", StatusCodes.Status403Forbidden);
        }

        if (durationSeconds > role.MaxSessionDurationSeconds)
        {
            throw new MeansException(
                MeansErrorCodes.ValidationError,
                $"Requested DurationSeconds ({durationSeconds}) exceeds role maximum ({role.MaxSessionDurationSeconds}).",
                StatusCodes.Status400BadRequest);
        }

        if (!string.IsNullOrWhiteSpace(caller.TenantId)
            && !string.IsNullOrWhiteSpace(role.TenantId)
            && !string.Equals(caller.TenantId, role.TenantId, StringComparison.Ordinal))
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Cross-tenant AssumeRole is not permitted.", StatusCodes.Status403Forbidden);
        }

        var evalContext = BuildStsPolicyContext(context, caller);

        // If the caller has identity policies attached, they must permit sts:AssumeRole on the target role.
        var callerPolicies = await iamStore.ResolveEffectivePoliciesAsync(caller, cancellationToken);
        if (callerPolicies.Count > 0)
        {
            var callerDecision = EvaluateIdentityPolicies(policyEvaluator, callerPolicies, "sts:AssumeRole", role.Arn, caller.AccessKey, evalContext);
            if (callerDecision != PolicyDecision.Allow)
            {
                throw new MeansException(MeansErrorCodes.AccessDenied, "Caller identity policy denies sts:AssumeRole.", StatusCodes.Status403Forbidden);
            }
        }

        // Enforce the role's AssumeRolePolicyDocument (trust policy).
        var trustDecision = policyEvaluator.EvaluateResourceArn(
            role.AssumeRolePolicyJson,
            "sts:AssumeRole",
            role.Arn,
            caller.AccessKey,
            PolicyPrincipalMode.Bucket,
            evalContext);
        if (trustDecision != PolicyDecision.Allow)
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Not authorized to assume the requested role.", StatusCodes.Status403Forbidden);
        }

        var effectiveTenant = role.TenantId ?? caller.TenantId;
        var account = string.IsNullOrWhiteSpace(effectiveTenant) ? "means" : effectiveTenant;
        var assumedRoleArn = $"arn:aws:sts::{account}:assumed-role/{role.RoleName}/{roleSessionName}";
        var assumedRoleId = $"AROA{RandomUpperAlphanumeric(16)}:{roleSessionName}";
        var expiration = DateTimeOffset.UtcNow.AddSeconds(durationSeconds);

        var session = new StsSessionCredential(
            AccessKeyId: "ASIA" + RandomUpperAlphanumeric(16),
            SecretAccessKey: RandomSecret(32),
            SessionToken: "IQoJb3JpZ2luX2Vj" + RandomSecret(48),
            Expiration: expiration,
            PrincipalArn: assumedRoleArn,
            AssumedRoleName: role.RoleName,
            RoleSessionName: roleSessionName,
            SourceAccessKey: caller.AccessKey,
            TenantId: effectiveTenant,
            UserName: caller.UserName,
            InlinePolicyJson: inlinePolicy);

        await iamStore.CreateStsSessionAsync(session, cancellationToken);
        await consoleStore.AppendAuditAsync(
            new AuditEntry(
                0,
                DateTimeOffset.UtcNow,
                caller.UserName ?? caller.AccessKey,
                "sts.assume-role",
                role.Arn,
                "success",
                $"Session={roleSessionName}; AccessKeyId={session.AccessKeyId}; ExpiresAt={expiration:O}."),
            cancellationToken);

        var xml = $"""
            <AssumeRoleResponse xmlns="{StsNamespace}">
              <AssumeRoleResult>
                <AssumedRoleUser>
                  <AssumedRoleId>{EscapeXml(assumedRoleId)}</AssumedRoleId>
                  <Arn>{EscapeXml(assumedRoleArn)}</Arn>
                </AssumedRoleUser>
                <Credentials>
                  <AccessKeyId>{EscapeXml(session.AccessKeyId)}</AccessKeyId>
                  <SecretAccessKey>{EscapeXml(session.SecretAccessKey)}</SecretAccessKey>
                  <SessionToken>{EscapeXml(session.SessionToken)}</SessionToken>
                  <Expiration>{expiration.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}</Expiration>
                </Credentials>
              </AssumeRoleResult>
              <ResponseMetadata>
                <RequestId>{EscapeXml(requestId)}</RequestId>
              </ResponseMetadata>
            </AssumeRoleResponse>
            """;

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/xml; charset=utf-8";
        await context.Response.WriteAsync(xml, cancellationToken);
    }

    private static async Task HandleGetSessionTokenAsync(
        HttpContext context,
        Dictionary<string, string> parameters,
        AccessKeyCredential caller,
        IIamStore iamStore,
        IConsoleStore consoleStore,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (caller.IsTemporary)
        {
            throw new MeansException(MeansErrorCodes.AccessDenied, "Cannot call GetSessionToken with temporary session credentials.", StatusCodes.Status403Forbidden);
        }

        var durationSeconds = 3600;
        if (parameters.TryGetValue("DurationSeconds", out var durationText) && !string.IsNullOrWhiteSpace(durationText))
        {
            if (!int.TryParse(durationText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out durationSeconds)
                || durationSeconds <= 0
                || durationSeconds > 129_600)
            {
                throw new MeansException(MeansErrorCodes.ValidationError, "DurationSeconds must be between 1 and 129600.", StatusCodes.Status400BadRequest);
            }
        }

        var effectivePolicies = await iamStore.ResolveEffectivePoliciesAsync(caller, cancellationToken);
        var expiration = DateTimeOffset.UtcNow.AddSeconds(durationSeconds);
        var session = new StsSessionCredential(
            AccessKeyId: "ASIA" + RandomUpperAlphanumeric(16),
            SecretAccessKey: RandomSecret(32),
            SessionToken: "IQoJb3JpZ2luX2Vj" + RandomSecret(48),
            Expiration: expiration,
            PrincipalArn: caller.PrincipalArn ?? $"arn:aws:iam::means:access-key/{caller.AccessKey}",
            AssumedRoleName: null,
            RoleSessionName: null,
            SourceAccessKey: caller.AccessKey,
            TenantId: caller.TenantId,
            UserName: caller.UserName,
            InlinePolicyJson: null,
            EffectivePolicies: effectivePolicies.Count > 0 ? effectivePolicies : null);

        await iamStore.CreateStsSessionAsync(session, cancellationToken);
        await consoleStore.AppendAuditAsync(
            new AuditEntry(
                0,
                DateTimeOffset.UtcNow,
                caller.UserName ?? caller.AccessKey,
                "sts.get-session-token",
                caller.AccessKey,
                "success",
                $"AccessKeyId={session.AccessKeyId}; ExpiresAt={expiration:O}."),
            cancellationToken);

        var xml = $"""
            <GetSessionTokenResponse xmlns="{StsNamespace}">
              <GetSessionTokenResult>
                <Credentials>
                  <AccessKeyId>{EscapeXml(session.AccessKeyId)}</AccessKeyId>
                  <SecretAccessKey>{EscapeXml(session.SecretAccessKey)}</SecretAccessKey>
                  <SessionToken>{EscapeXml(session.SessionToken)}</SessionToken>
                  <Expiration>{expiration.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)}</Expiration>
                </Credentials>
              </GetSessionTokenResult>
              <ResponseMetadata>
                <RequestId>{EscapeXml(requestId)}</RequestId>
              </ResponseMetadata>
            </GetSessionTokenResponse>
            """;

        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = "text/xml; charset=utf-8";
        await context.Response.WriteAsync(xml, cancellationToken);
    }

    private static PolicyEvaluationContext BuildStsPolicyContext(HttpContext context, AccessKeyCredential caller)
    {
        var ip = ClientIpResolver.Resolve(context);
        return new PolicyEvaluationContext(
            SourceIp: ip == ClientIpResolver.UnknownClient ? null : ip,
            SecureTransport: context.Request.IsHttps,
            CurrentTime: DateTimeOffset.UtcNow,
            PrincipalArn: caller.PrincipalArn,
            UserName: caller.UserName ?? caller.AccessKey,
            TenantId: caller.TenantId);
    }

    private static PolicyDecision EvaluateIdentityPolicies(
        BucketPolicyEvaluator evaluator,
        IReadOnlyList<string> policies,
        string action,
        string resourceArn,
        string principal,
        PolicyEvaluationContext context)
    {
        var decision = PolicyDecision.Neutral;
        foreach (var policy in policies)
        {
            var result = evaluator.EvaluateResourceArn(policy, action, resourceArn, principal, PolicyPrincipalMode.AccessKey, context);
            if (result == PolicyDecision.Deny)
            {
                return PolicyDecision.Deny;
            }

            if (result == PolicyDecision.Allow)
            {
                decision = PolicyDecision.Allow;
            }
        }

        return decision;
    }

    private static async Task<Dictionary<string, string>> ReadParametersAsync(HttpContext context, CancellationToken cancellationToken)
    {
        Dictionary<string, string> parameters = [with(StringComparer.OrdinalIgnoreCase)];
        foreach (var pair in context.Request.Query)
        {
            var value = pair.Value.FirstOrDefault();
            if (value is not null)
            {
                parameters[pair.Key] = value;
            }
        }

        if (context.Request.HasFormContentType)
        {
            var form = await context.Request.ReadFormAsync(cancellationToken);
            foreach (var pair in form)
            {
                var value = pair.Value.FirstOrDefault();
                if (value is not null)
                {
                    parameters[pair.Key] = value;
                }
            }
        }

        return parameters;
    }

    private static async Task WriteStsErrorAsync(
        HttpContext context,
        int statusCode,
        string code,
        string message,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/xml; charset=utf-8";
        var xml = $"""
            <ErrorResponse xmlns="{StsNamespace}">
              <Error>
                <Type>Sender</Type>
                <Code>{EscapeXml(code)}</Code>
                <Message>{EscapeXml(message)}</Message>
              </Error>
              <RequestId>{EscapeXml(requestId)}</RequestId>
            </ErrorResponse>
            """;
        await context.Response.WriteAsync(xml, cancellationToken);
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

    private static string RandomSecret(int byteLength)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteLength);
        return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static string EscapeXml(string value)
    {
        return SecurityElement.Escape(value) ?? string.Empty;
    }
}
