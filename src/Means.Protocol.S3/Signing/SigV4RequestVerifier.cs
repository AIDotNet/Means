using System.Globalization;
using Means.Core;
using Microsoft.AspNetCore.Http;

namespace Means.Protocol.S3;

internal union CredentialValidationResult(AccessKeyCredential, SigV4AuthFailure);

/// <summary>
/// Verifies S3/IAM/STS SigV4 authentication for both Authorization headers and query presigned URLs.
/// Supports permanent access keys as well as short-lived STS session credentials with strict
/// expiration and <c>x-amz-security-token</c> / <c>X-Amz-Security-Token</c> validation.
/// </summary>
public sealed class SigV4RequestVerifier
{
    private const int MaxPresignExpiresSeconds = 7 * 24 * 60 * 60;
    private static readonly TimeSpan MaxHeaderClockSkew = TimeSpan.FromMinutes(15);
    private static readonly string[] DefaultS3Services = ["s3"];

    public Task<SigV4AuthResult> VerifyAsync(
        HttpRequest request,
        Func<string, CancellationToken, Task<AccessKeyCredential?>> credentialResolver,
        CancellationToken cancellationToken)
    {
        return VerifyAsync(request, credentialResolver, DefaultS3Services, cancellationToken);
    }

    public async Task<SigV4AuthResult> VerifyAsync(
        HttpRequest request,
        Func<string, CancellationToken, Task<AccessKeyCredential?>> credentialResolver,
        IReadOnlyCollection<string> allowedServices,
        CancellationToken cancellationToken)
    {
        var services = allowedServices is { Count: > 0 } ? allowedServices : DefaultS3Services;

        if (request.Query.ContainsKey("X-Amz-Algorithm"))
        {
            return await VerifyPresignedAsync(request, credentialResolver, services, cancellationToken);
        }

        if (request.Headers.Authorization.Count > 0)
        {
            return await VerifyHeaderAsync(request, credentialResolver, services, cancellationToken);
        }

        return new SigV4Anonymous();
    }

    private static async Task<SigV4AuthResult> VerifyHeaderAsync(
        HttpRequest request,
        Func<string, CancellationToken, Task<AccessKeyCredential?>> credentialResolver,
        IReadOnlyCollection<string> allowedServices,
        CancellationToken cancellationToken)
    {
        var authorization = request.Headers.Authorization.ToString();
        var parsedHeader = SigV4AuthorizationHeader.Parse(authorization);
        if (parsedHeader is not ParsedSigV4Header header)
        {
            return parsedHeader switch
            {
                UnsupportedAuthScheme => new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Unsupported authorization scheme."),
                MalformedAuthHeader => new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Malformed authorization header."),
                _ => new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Malformed authorization header.")
            };
        }

        var credential = SigV4CredentialScope.Parse(header.Credential);
        if (credential is null || !allowedServices.Contains(credential.Service, StringComparer.Ordinal))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Malformed credential scope.");
        }

        if (!ContainsSignedHeader(header.SignedHeaders, "host"))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Host header must be signed.");
        }

        var amzDate = request.Headers["x-amz-date"].ToString();
        if (string.IsNullOrWhiteSpace(amzDate)
            || !DateTimeOffset.TryParseExact(
                amzDate,
                "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var signedAt))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Missing or invalid x-amz-date.");
        }

        if (!amzDate.AsSpan(0, 8).Equals(credential.Date.AsSpan(), StringComparison.Ordinal))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Credential date does not match x-amz-date.");
        }

        if ((DateTimeOffset.UtcNow - signedAt).Duration() > MaxHeaderClockSkew)
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Request timestamp is outside the allowed clock skew window.");
        }

        var storedCredential = await credentialResolver(credential.AccessKey, cancellationToken);
        var validation = ValidateCredentialAndToken(
            storedCredential,
            request.Headers["x-amz-security-token"].FirstOrDefault());

        return validation switch
        {
            SigV4AuthFailure failure => failure,
            AccessKeyCredential validCredential => VerifyHeaderSignature(request, validCredential, credential, amzDate, header.SignedHeaders, header.Signature)
        };
    }

    private static SigV4AuthResult VerifyHeaderSignature(
        HttpRequest request,
        AccessKeyCredential credential,
        SigV4CredentialScope scope,
        string amzDate,
        string signedHeaders,
        string providedSignature)
    {
        var payloadHash = request.Headers["x-amz-content-sha256"].FirstOrDefault() ?? "UNSIGNED-PAYLOAD";
        var canonicalRequest = SigV4CanonicalRequest.Build(
            request,
            signedHeaders,
            payloadHash,
            includeSignature: true);
        var expectedSignature = SigV4Cryptography.ComputeSignature(credential.SecretKey, scope, amzDate, canonicalRequest);

        return SigV4Cryptography.FixedTimeEquals(expectedSignature, providedSignature)
            ? new SigV4Authenticated(scope.AccessKey)
            : new SigV4AuthFailure(MeansErrorCodes.SignatureDoesNotMatch, "The request signature does not match.");
    }

    private static bool ContainsSignedHeader(string signedHeaders, string target)
    {
        var span = signedHeaders.AsSpan();
        while (!span.IsEmpty)
        {
            var sep = span.IndexOf(';');
            var token = (sep < 0 ? span : span[..sep]).Trim();
            if (token.Equals(target.AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (sep < 0)
            {
                break;
            }

            span = span[(sep + 1)..];
        }

        return false;
    }

    private static async Task<SigV4AuthResult> VerifyPresignedAsync(
        HttpRequest request,
        Func<string, CancellationToken, Task<AccessKeyCredential?>> credentialResolver,
        IReadOnlyCollection<string> allowedServices,
        CancellationToken cancellationToken)
    {
        var algorithm = request.Query["X-Amz-Algorithm"].ToString();
        if (!algorithm.Equals("AWS4-HMAC-SHA256", StringComparison.Ordinal))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Unsupported presign algorithm.");
        }

        var credential = SigV4CredentialScope.Parse(request.Query["X-Amz-Credential"].ToString());
        if (credential is null || !allowedServices.Contains(credential.Service, StringComparer.Ordinal))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Malformed credential scope.");
        }

        var signature = request.Query["X-Amz-Signature"].ToString();
        var signedHeaders = request.Query["X-Amz-SignedHeaders"].ToString();
        var amzDate = request.Query["X-Amz-Date"].ToString();
        if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrWhiteSpace(signedHeaders) || string.IsNullOrWhiteSpace(amzDate))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Missing presign parameters.");
        }

        if (!DateTimeOffset.TryParseExact(
                amzDate,
                "yyyyMMdd'T'HHmmss'Z'",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var signedAt))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Invalid presign timestamp.");
        }

        if (!int.TryParse(request.Query["X-Amz-Expires"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var expiresSeconds)
            || expiresSeconds <= 0)
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Invalid presign expiration.");
        }

        if (expiresSeconds > MaxPresignExpiresSeconds)
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Presign expiration exceeds the maximum allowed duration.");
        }

        if (DateTimeOffset.UtcNow > signedAt.AddSeconds(expiresSeconds))
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Presigned URL has expired.");
        }

        var storedCredential = await credentialResolver(credential.AccessKey, cancellationToken);
        var validation = ValidateCredentialAndToken(
            storedCredential,
            request.Query["X-Amz-Security-Token"].FirstOrDefault());

        return validation switch
        {
            SigV4AuthFailure failure => failure,
            AccessKeyCredential validCredential => VerifyPresignedSignature(request, validCredential, credential, amzDate, signedHeaders, signature)
        };
    }

    private static SigV4AuthResult VerifyPresignedSignature(
        HttpRequest request,
        AccessKeyCredential credential,
        SigV4CredentialScope scope,
        string amzDate,
        string signedHeaders,
        string signature)
    {
        var canonicalRequest = SigV4CanonicalRequest.Build(
            request,
            signedHeaders,
            "UNSIGNED-PAYLOAD",
            includeSignature: false);
        var expectedSignature = SigV4Cryptography.ComputeSignature(credential.SecretKey, scope, amzDate, canonicalRequest);

        return SigV4Cryptography.FixedTimeEquals(expectedSignature, signature)
            ? new SigV4Authenticated(scope.AccessKey)
            : new SigV4AuthFailure(MeansErrorCodes.SignatureDoesNotMatch, "The request signature does not match.");
    }

    private static CredentialValidationResult ValidateCredentialAndToken(
        AccessKeyCredential? storedCredential,
        string? providedSecurityToken)
    {
        if (storedCredential is null)
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Unknown or disabled access key.");
        }

        if (storedCredential.IsTemporary)
        {
            if (storedCredential.ExpiresAt is not null && DateTimeOffset.UtcNow >= storedCredential.ExpiresAt.Value)
            {
                return new SigV4AuthFailure(MeansErrorCodes.ExpiredToken, "The provided security token has expired.");
            }

            if (string.IsNullOrEmpty(providedSecurityToken)
                || string.IsNullOrEmpty(storedCredential.SessionToken)
                || !SigV4Cryptography.FixedTimeEquals(storedCredential.SessionToken, providedSecurityToken))
            {
                return new SigV4AuthFailure(MeansErrorCodes.InvalidToken, "The provided security token is invalid or missing.");
            }
        }
        else if (!string.IsNullOrEmpty(providedSecurityToken))
        {
            return new SigV4AuthFailure(MeansErrorCodes.InvalidToken, "A security token is not valid for permanent credentials.");
        }

        if (!storedCredential.Enabled)
        {
            return new SigV4AuthFailure(MeansErrorCodes.AccessDenied, "Unknown or disabled access key.");
        }

        return storedCredential;
    }
}
