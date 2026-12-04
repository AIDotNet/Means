using System.Security.Cryptography;
using System.Text;
using Means.Core;

namespace Means.Security;

/// <summary>
/// Authorization policy names for console RBAC.
/// </summary>
public static class ConsolePolicyNames
{
    public const string Admin = "ConsoleAdmin";
    public const string Operator = "ConsoleOperator";
    public const string Auditor = "ConsoleAuditor";
    public const string ReadOnly = "ConsoleReadOnly";
}

/// <summary>
/// Represents a verified console user identity before cookie claims are issued.
/// </summary>
public sealed record AuthenticatedConsoleUser(
    string UserName,
    ConsoleUserRole Role,
    string SecurityStamp,
    string AuthSource,
    string? TenantId = null);

/// <summary>
/// Rejected console authentication attempt.
/// </summary>
public readonly record struct InvalidConsoleCredentials;

/// <summary>
/// C# 15 union representing the outcome of console credential verification.
/// </summary>
public union ConsoleAuthOutcome(AuthenticatedConsoleUser, InvalidConsoleCredentials);

/// <summary>
/// Credential verification helpers for the built-in console.
/// Both user name and password are compared through fixed-length SHA-256 digests so the comparison is
/// constant time with respect to the secret and does not leak password length.
/// </summary>
public static class ConsoleCredentials
{
    private const int MaxUserNameLength = 256;
    private const int MaxPasswordLength = 1024;
    private const string SecurityStampClaimType = "means:security-stamp";
    private const string AuthSourceClaimType = "means:auth-source";
    private const string TenantClaimType = "means:tenant";

    public const string ConfigAuthSource = "config";
    public const string IamAuthSource = "iam";

    public static string SecurityStampClaim => SecurityStampClaimType;

    public static string AuthSourceClaim => AuthSourceClaimType;

    public static string TenantClaim => TenantClaimType;

    public static bool Verify(ConsoleOptions options, string? userName, string? password) =>
        Authenticate(options, userName, password) is AuthenticatedConsoleUser;

    public static ConsoleAuthOutcome Authenticate(
        ConsoleOptions options,
        string? userName,
        string? password)
    {
        if (userName is null || password is null
            || userName.Length > MaxUserNameLength
            || password.Length > MaxPasswordLength)
        {
            return new InvalidConsoleCredentials();
        }

        var userNameHash = Hash(userName);
        var passwordHash = Hash(password);

        var expectedAdminUserHash = Hash(options.AdminUser ?? string.Empty);
        var expectedAdminPasswordHash = Hash(options.AdminPassword ?? string.Empty);
        if (CryptographicOperations.FixedTimeEquals(userNameHash, expectedAdminUserHash)
            & CryptographicOperations.FixedTimeEquals(passwordHash, expectedAdminPasswordHash))
        {
            return new AuthenticatedConsoleUser(
                options.AdminUser ?? string.Empty,
                ConsoleUserRole.Admin,
                ComputeSecurityStamp(options),
                ConfigAuthSource,
                TenantId: null);
        }

        if (options.Users is { Count: > 0 })
        {
            AuthenticatedConsoleUser? matched = null;
            foreach (var account in options.Users)
            {
                if (account is null || !account.Enabled || string.IsNullOrEmpty(account.UserName))
                {
                    continue;
                }

                var candidateUserHash = Hash(account.UserName);
                var candidatePasswordHash = Hash(account.Password ?? string.Empty);
                var matches = CryptographicOperations.FixedTimeEquals(userNameHash, candidateUserHash)
                    & CryptographicOperations.FixedTimeEquals(passwordHash, candidatePasswordHash);
                if (matches && matched is null)
                {
                    matched = new AuthenticatedConsoleUser(
                        account.UserName,
                        account.Role,
                        ComputeUserSecurityStamp(account.UserName, account.Password ?? string.Empty, account.Role),
                        ConfigAuthSource,
                        account.TenantId);
                }
            }

            if (matched is not null)
            {
                return matched;
            }
        }

        return new InvalidConsoleCredentials();
    }

    /// <summary>
    /// Derives a stamp from the configured administrator credentials. The stamp is stored as a claim and validated on
    /// every authenticated request, so changing the administrator password invalidates existing sessions.
    /// </summary>
    public static string ComputeSecurityStamp(ConsoleOptions options)
    {
        var material = Encoding.UTF8.GetBytes(
            (options.AdminUser ?? string.Empty) + "\n" + (options.AdminPassword ?? string.Empty));
        return Convert.ToHexString(SHA256.HashData(material));
    }

    public static string ComputeUserSecurityStamp(string userName, string secretOrHash, ConsoleUserRole role)
    {
        var material = Encoding.UTF8.GetBytes(
            (userName ?? string.Empty) + "\n" + (secretOrHash ?? string.Empty) + "\n" + role);
        return Convert.ToHexString(SHA256.HashData(material));
    }

    public static bool SecurityStampMatches(ConsoleOptions options, string? stamp)
    {
        if (string.IsNullOrEmpty(stamp))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Hash(stamp),
            Hash(ComputeSecurityStamp(options)));
    }

    public static bool SecurityStampMatchesForUser(ConsoleOptions options, string? userName, string? stamp)
    {
        if (string.IsNullOrEmpty(stamp))
        {
            return false;
        }

        if (string.IsNullOrEmpty(userName) || string.Equals(userName, options.AdminUser, StringComparison.Ordinal))
        {
            return SecurityStampMatches(options, stamp);
        }

        if (options.Users is { Count: > 0 })
        {
            var account = options.Users.FirstOrDefault(item =>
                item is not null
                && item.Enabled
                && string.Equals(item.UserName, userName, StringComparison.Ordinal));
            if (account is not null)
            {
                var expected = ComputeUserSecurityStamp(account.UserName, account.Password ?? string.Empty, account.Role);
                return CryptographicOperations.FixedTimeEquals(Hash(stamp), Hash(expected));
            }
        }

        return false;
    }

    public static bool SecurityStampMatchesExpected(string expectedStamp, string? providedStamp)
    {
        if (string.IsNullOrEmpty(expectedStamp) || string.IsNullOrEmpty(providedStamp))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(Hash(providedStamp), Hash(expectedStamp));
    }

    /// <summary>
    /// Bounds and strips control characters from user-supplied audit actors so failed logins cannot
    /// inject newlines or grow the audit record without limit.
    /// </summary>
    public static string NormalizeActor(string? userName)
    {
        var value = (userName ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return "anonymous";
        }

        if (value.Length > 128)
        {
            value = value[..128];
        }

        return string.Create(value.Length, value, static (span, source) =>
        {
            for (var index = 0; index < source.Length; index++)
            {
                span[index] = char.IsControl(source[index]) ? '?' : source[index];
            }
        });
    }

    private static byte[] Hash(string value)
    {
        return SHA256.HashData(Encoding.UTF8.GetBytes(value));
    }
}
