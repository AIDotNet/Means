using System.Security.Cryptography;
using System.Text;

namespace Means.Security;

/// <summary>
/// Credential verification helpers for the console administrator.
/// Both user name and password are compared through fixed-length SHA-256 digests so the comparison is
/// constant time with respect to the secret and does not leak password length.
/// </summary>
public static class ConsoleCredentials
{
    private const int MaxUserNameLength = 256;
    private const int MaxPasswordLength = 1024;
    private const string SecurityStampClaimType = "means:security-stamp";

    public static string SecurityStampClaim => SecurityStampClaimType;

    public static bool Verify(ConsoleOptions options, string? userName, string? password)
    {
        if (userName is null || password is null
            || userName.Length > MaxUserNameLength
            || password.Length > MaxPasswordLength)
        {
            return false;
        }

        var userNameHash = Hash(userName);
        var expectedUserNameHash = Hash(options.AdminUser ?? string.Empty);
        var passwordHash = Hash(password);
        var expectedPasswordHash = Hash(options.AdminPassword ?? string.Empty);

        // Bitwise AND: both comparisons always execute, so a wrong user name and a wrong password
        // take the same code path.
        return CryptographicOperations.FixedTimeEquals(userNameHash, expectedUserNameHash)
            & CryptographicOperations.FixedTimeEquals(passwordHash, expectedPasswordHash);
    }

    /// <summary>
    /// Derives a stamp from the configured credentials. The stamp is stored as a claim and validated on
    /// every authenticated request, so changing the administrator password invalidates existing sessions.
    /// </summary>
    public static string ComputeSecurityStamp(ConsoleOptions options)
    {
        var material = Encoding.UTF8.GetBytes(
            (options.AdminUser ?? string.Empty) + "\n" + (options.AdminPassword ?? string.Empty));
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
