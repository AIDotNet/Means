using System.Net;
using Means.Security;
using Microsoft.AspNetCore.Http;

namespace Means.IntegrationTests;

public sealed class LoginAttemptTrackerTests
{
    private static readonly DateTimeOffset Origin = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void IpLocksOutAfterThresholdWithExponentialBackoff()
    {
        var tracker = new LoginAttemptTracker();
        var options = Options(maxPerIp: 3, maxPerUser: 100);

        var first = Assert.IsType<LoginAttemptAllowed>(tracker.RecordFailure("203.0.113.10", "admin", Origin, options).Value);
        Assert.Equal(2, first.RemainingAttempts);

        var second = Assert.IsType<LoginAttemptAllowed>(tracker.RecordFailure("203.0.113.10", "admin", Origin.AddSeconds(1), options).Value);
        Assert.Equal(1, second.RemainingAttempts);

        var third = Assert.IsType<LoginAttemptLockedOut>(tracker.RecordFailure("203.0.113.10", "admin", Origin.AddSeconds(2), options).Value);
        Assert.InRange(third.RetryAfter.TotalSeconds, 29, 31);

        var blocked = Assert.IsType<LoginAttemptLockedOut>(tracker.Check("203.0.113.10", "admin", Origin.AddSeconds(10), options).Value);
        Assert.InRange(blocked.RetryAfter.TotalSeconds, 21, 23);

        // After the first lockout expires, the next failure doubles the duration.
        var fourth = Assert.IsType<LoginAttemptLockedOut>(tracker.RecordFailure("203.0.113.10", "admin", Origin.AddSeconds(32), options).Value);
        Assert.InRange(fourth.RetryAfter.TotalSeconds, 59, 61);
    }

    [Fact]
    public void DifferentIpsShareTheUserDimension()
    {
        var tracker = new LoginAttemptTracker();
        var options = Options(maxPerIp: 100, maxPerUser: 3);

        tracker.RecordFailure("203.0.113.1", "admin", Origin, options);
        tracker.RecordFailure("203.0.113.2", "admin", Origin, options);
        var status = tracker.RecordFailure("203.0.113.3", "admin", Origin, options);

        Assert.True(status is LoginAttemptLockedOut);
        Assert.True(tracker.Check("203.0.113.4", "admin", Origin, options) is LoginAttemptLockedOut);
        Assert.True(tracker.Check("203.0.113.4", "other", Origin, options) is LoginAttemptAllowed);
    }

    [Fact]
    public void LargeConfiguredThresholdStillLocksOut()
    {
        var tracker = new LoginAttemptTracker();
        var options = Options(maxPerIp: 100, maxPerUser: 100);

        LoginAttemptStatus status = default;
        for (var index = 0; index < 100; index++)
        {
            status = tracker.RecordFailure("203.0.113.1", "admin", Origin.AddSeconds(index), options);
        }

        Assert.True(status is LoginAttemptLockedOut);
    }

    [Fact]
    public void SuccessClearsFailures()
    {
        var tracker = new LoginAttemptTracker();
        var options = Options(maxPerIp: 2, maxPerUser: 2);

        tracker.RecordFailure("203.0.113.1", "admin", Origin, options);
        tracker.RecordSuccess("203.0.113.1", "admin");

        var status = Assert.IsType<LoginAttemptAllowed>(tracker.Check("203.0.113.1", "admin", Origin, options).Value);
        Assert.Equal(2, status.RemainingAttempts);
    }

    [Fact]
    public void SlidingWindowForgetsOldFailures()
    {
        var tracker = new LoginAttemptTracker();
        var options = Options(maxPerIp: 3, maxPerUser: 3, windowMinutes: 15);

        tracker.RecordFailure("203.0.113.1", "admin", Origin, options);
        tracker.RecordFailure("203.0.113.1", "admin", Origin.AddMinutes(1), options);

        var status = Assert.IsType<LoginAttemptAllowed>(tracker.Check("203.0.113.1", "admin", Origin.AddMinutes(17), options).Value);
        Assert.Equal(3, status.RemainingAttempts);
    }

    [Fact]
    public void UserNameComparisonIsCaseInsensitiveForLockout()
    {
        var tracker = new LoginAttemptTracker();
        var options = Options(maxPerIp: 100, maxPerUser: 2);

        tracker.RecordFailure("203.0.113.1", "Admin", Origin, options);
        var status = tracker.RecordFailure("203.0.113.1", "ADMIN", Origin, options);

        Assert.True(status is LoginAttemptLockedOut);
    }

    [Fact]
    public void VerifyRejectsWrongAndOversizedCredentials()
    {
        var options = new ConsoleOptions { AdminUser = "admin", AdminPassword = "correct-horse-battery" };

        Assert.True(ConsoleCredentials.Verify(options, "admin", "correct-horse-battery"));
        Assert.False(ConsoleCredentials.Verify(options, "admin", "wrong"));
        Assert.False(ConsoleCredentials.Verify(options, "other", "correct-horse-battery"));
        Assert.False(ConsoleCredentials.Verify(options, null, "correct-horse-battery"));
        Assert.False(ConsoleCredentials.Verify(options, "admin", new string('x', 1025)));
    }

    [Fact]
    public void SecurityStampChangesWhenPasswordChanges()
    {
        var options = new ConsoleOptions { AdminUser = "admin", AdminPassword = "correct-horse-battery" };
        var stamp = ConsoleCredentials.ComputeSecurityStamp(options);

        Assert.True(ConsoleCredentials.SecurityStampMatches(options, stamp));
        Assert.False(ConsoleCredentials.SecurityStampMatches(
            new ConsoleOptions { AdminUser = "admin", AdminPassword = "different-password" },
            stamp));
    }

    [Fact]
    public void ClientIpResolverNormalizesIpv4MappedAddresses()
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:10.0.0.5");
        Assert.Equal("10.0.0.5", ClientIpResolver.Resolve(context));

        context.Connection.RemoteIpAddress = null;
        Assert.Equal(ClientIpResolver.UnknownClient, ClientIpResolver.Resolve(context));
    }

    [Fact]
    public void NormalizeActorBoundsAndStripsControlCharacters()
    {
        Assert.Equal("anonymous", ConsoleCredentials.NormalizeActor(null));
        Assert.Equal("anonymous", ConsoleCredentials.NormalizeActor("   "));
        Assert.Equal("a?b", ConsoleCredentials.NormalizeActor("a\nb"));
        Assert.Equal(128, ConsoleCredentials.NormalizeActor(new string('x', 500)).Length);
    }

    private static ConsoleOptions Options(int maxPerIp, int maxPerUser, int windowMinutes = 15)
    {
        return new ConsoleOptions
        {
            AdminUser = "admin",
            AdminPassword = "correct-horse-battery",
            MaxFailedAttemptsPerIp = maxPerIp,
            MaxFailedAttemptsPerUser = maxPerUser,
            FailureWindowMinutes = windowMinutes,
            InitialLockoutSeconds = 30,
            MaxLockoutSeconds = 900
        };
    }
}
