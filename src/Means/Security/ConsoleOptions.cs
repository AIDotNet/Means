using Means.Core;

namespace Means.Security;

/// <summary>
/// Local administrator configuration for the built-in console.
/// Development has deterministic defaults; production must override both values at startup.
/// </summary>
public sealed class ConsoleOptions
{
    public const string DefaultAdminUser = "admin";
    public const string DefaultAdminPassword = "meansadmin";

    /// <summary>Minimum password length accepted for the console administrator outside Development.</summary>
    public const int MinimumAdminPasswordLength = 12;

    public string AdminUser { get; set; } = DefaultAdminUser;

    public string AdminPassword { get; set; } = DefaultAdminPassword;

    /// <summary>
    /// Optional additional RBAC console users alongside the built-in <see cref="AdminUser"/>.
    /// </summary>
    public List<ConsoleUserAccount> Users { get; set; } = [];

    public int SessionHours { get; set; } = 8;

    /// <summary>
    /// Number of failed attempts a single client IP may make inside <see cref="FailureWindowMinutes"/>
    /// before the IP is locked out. Set to <see cref="int.MaxValue"/> to disable IP lockouts.
    /// </summary>
    public int MaxFailedAttemptsPerIp { get; set; } = 10;

    /// <summary>
    /// Number of failed attempts a single user name may accumulate inside <see cref="FailureWindowMinutes"/>
    /// before the account is locked out. This dimension stops distributed attempts that rotate source IPs.
    /// </summary>
    public int MaxFailedAttemptsPerUser { get; set; } = 20;

    /// <summary>Sliding window used to count failed attempts before they age out.</summary>
    public int FailureWindowMinutes { get; set; } = 15;

    /// <summary>First lockout duration. Every further failure beyond the threshold doubles it.</summary>
    public int InitialLockoutSeconds { get; set; } = 30;

    /// <summary>Upper bound for the exponential lockout so legitimate users are never locked out forever.</summary>
    public int MaxLockoutSeconds { get; set; } = 900;

    /// <summary>
    /// Artificial delay applied to failed credential checks. It slows down high-rate guessing even when an
    /// attacker rotates IPs. Set to 0 in latency-sensitive environments.
    /// </summary>
    public int FailedAuthenticationDelayMilliseconds { get; set; } = 250;
}
