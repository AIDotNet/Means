using System.Globalization;

namespace Means.Core;

/// <summary>
/// Request context keys supplied to <see cref="BucketPolicyEvaluator"/> for evaluating AWS IAM/S3 Condition blocks.
/// </summary>
public sealed record PolicyEvaluationContext(
    string? SourceIp = null,
    bool? SecureTransport = null,
    DateTimeOffset? CurrentTime = null,
    string? PrincipalArn = null,
    string? UserName = null,
    string? Prefix = null,
    string? CannedAcl = null,
    string? ServerSideEncryption = null,
    string? TenantId = null,
    IReadOnlyDictionary<string, string>? AdditionalValues = null)
{
    public bool TryGetValue(string key, out string value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            value = string.Empty;
            return false;
        }

        if (string.Equals(key, "aws:SourceIp", StringComparison.OrdinalIgnoreCase))
        {
            return TryReturn(SourceIp, out value);
        }

        if (string.Equals(key, "aws:SecureTransport", StringComparison.OrdinalIgnoreCase))
        {
            if (SecureTransport is null)
            {
                value = string.Empty;
                return false;
            }

            value = SecureTransport.Value ? "true" : "false";
            return true;
        }

        if (string.Equals(key, "aws:CurrentTime", StringComparison.OrdinalIgnoreCase))
        {
            var time = (CurrentTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
            value = time.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            return true;
        }

        if (string.Equals(key, "aws:EpochTime", StringComparison.OrdinalIgnoreCase))
        {
            var time = (CurrentTime ?? DateTimeOffset.UtcNow).ToUniversalTime();
            value = time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
            return true;
        }

        if (string.Equals(key, "aws:PrincipalArn", StringComparison.OrdinalIgnoreCase))
        {
            return TryReturn(PrincipalArn, out value);
        }

        if (string.Equals(key, "aws:username", StringComparison.OrdinalIgnoreCase))
        {
            return TryReturn(UserName, out value);
        }

        if (string.Equals(key, "s3:prefix", StringComparison.OrdinalIgnoreCase))
        {
            if (Prefix is null)
            {
                value = string.Empty;
                return false;
            }

            value = Prefix;
            return true;
        }

        if (string.Equals(key, "s3:x-amz-acl", StringComparison.OrdinalIgnoreCase))
        {
            return TryReturn(CannedAcl, out value);
        }

        if (string.Equals(key, "s3:x-amz-server-side-encryption", StringComparison.OrdinalIgnoreCase))
        {
            return TryReturn(ServerSideEncryption, out value);
        }

        if (string.Equals(key, "means:tenant", StringComparison.OrdinalIgnoreCase))
        {
            return TryReturn(TenantId, out value);
        }

        if (AdditionalValues is not null)
        {
            foreach (var entry in AdditionalValues)
            {
                if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }
        }

        value = string.Empty;
        return false;
    }

    private static bool TryReturn(string? candidate, out string value)
    {
        if (string.IsNullOrEmpty(candidate))
        {
            value = string.Empty;
            return false;
        }

        value = candidate;
        return true;
    }
}
