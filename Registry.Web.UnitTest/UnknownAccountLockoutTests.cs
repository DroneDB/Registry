using System;
using Microsoft.AspNetCore.Identity;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Services.Users;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The lockout of user names that are no account counts as Identity counts an account's wrong passwords (5 failures
/// lock the name for 5 minutes, the count starts again after it) and holds a bounded number of names. The refusal of a sign-in over a limit names the wait.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UnknownAccountLockoutTests"
/// </summary>
[TestFixture]
public sealed class UnknownAccountLockoutTests
{
    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private ManualClock _clock = null!;
    private UnknownAccountLockout _lockout = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new ManualClock();
        var identity = new IdentityOptions();
        identity.Lockout.MaxFailedAccessAttempts = 5;
        identity.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(5);
        _lockout = new UnknownAccountLockout(Microsoft.Extensions.Options.Options.Create(identity), _clock);
    }

    [Test]
    public void TheFifthFailure_LocksTheName_ForTheLockoutTime()
    {
        for (var i = 1; i < 5; i++)
            _lockout.AccessFailed("ghost").ShouldBeNull();
        _lockout.LockoutEnd("ghost").ShouldBeNull();

        var end = _lockout.AccessFailed("ghost");

        end.ShouldBe(_clock.Now.AddMinutes(5));
        _lockout.LockoutEnd("ghost").ShouldBe(end);
        _lockout.LockoutEnd("other").ShouldBeNull();
    }

    [Test]
    public void AfterTheLockout_TheCountStartsAgain()
    {
        for (var i = 0; i < 5; i++)
            _lockout.AccessFailed("ghost");

        _clock.Now = _clock.Now.AddMinutes(5);
        _lockout.LockoutEnd("ghost").ShouldBeNull();

        for (var i = 1; i < 5; i++)
            _lockout.AccessFailed("ghost").ShouldBeNull();
        _lockout.AccessFailed("ghost").ShouldNotBeNull();
    }

    [Test]
    public void FailuresAreForgotten_ADayAfterTheLastOne()
    {
        for (var i = 0; i < 4; i++)
            _lockout.AccessFailed("ghost");

        _clock.Now = _clock.Now + UnknownAccountLockout.FailureMemory;

        _lockout.AccessFailed("ghost").ShouldBeNull();
    }

    [Test]
    public void AFullStore_ForgetsTheOldestName_AndNeverGrowsPastItsCapacity()
    {
        _lockout.AccessFailed("oldest");
        for (var i = 1; i < UnknownAccountLockout.Capacity; i++)
        {
            _clock.Now = _clock.Now.AddMilliseconds(1);
            _lockout.AccessFailed($"name{i}");
        }
        _lockout.Count.ShouldBe(UnknownAccountLockout.Capacity);

        _clock.Now = _clock.Now.AddMilliseconds(1);
        _lockout.AccessFailed("newest");

        _lockout.Count.ShouldBe(UnknownAccountLockout.Capacity);
        // The failure of the forgotten name counts from one again: four more do not lock it
        for (var i = 0; i < 4; i++)
            _lockout.AccessFailed("oldest").ShouldBeNull();
    }

    [TestCase(1, "1 second")]
    [TestCase(45, "45 seconds")]
    [TestCase(59, "59 seconds")]
    [TestCase(60, "1 minute")]
    [TestCase(61, "2 minutes")]
    [TestCase(299, "5 minutes")]
    [TestCase(300, "5 minutes")]
    public void TheRefusal_NamesTheWait(int seconds, string wait)
    {
        var refusal = TooManyRequestsException.SignInAttempts(seconds);

        refusal.Message.ShouldBe($"Too many sign-in attempts, try again in {wait}");
        refusal.RetryAfterSeconds.ShouldBe(seconds);
        refusal.StatusCode.ShouldBe(429);
    }
}
