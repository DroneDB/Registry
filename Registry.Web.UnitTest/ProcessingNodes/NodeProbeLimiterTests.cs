using System;
using NUnit.Framework;
using Registry.Web.Exceptions;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Shouldly;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// The limit on probes of a node: one per user and host in each interval, counted from the last probe (not a window, so two
/// cannot pass at the edge of one), with the wait the refused call is told.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~NodeProbeLimiterTests"
/// </summary>
[TestFixture]
public sealed class NodeProbeLimiterTests
{
    private readonly ManualTimeProvider _time = new();

    private NodeProbeLimiter Limiter(int seconds = 10) => new(
        Microsoft.Extensions.Options.Options.Create(new ProcessingPlatformSettings { NodeProbeMinIntervalSeconds = seconds }), _time);

    [Test]
    public void TheSecondProbeInTheInterval_IsRefusedWithTheWait()
    {
        var limiter = Limiter();
        limiter.Acquire("u1", "node.example");
        _time.Advance(TimeSpan.FromSeconds(4));

        var ex = Should.Throw<TooManyRequestsException>(() => limiter.Acquire("u1", "node.example"));

        ex.StatusCode.ShouldBe(429);
        ex.RetryAfterSeconds.ShouldBe(6);
        ex.Message.ShouldBe("This node was checked a moment ago: try again in 6 seconds");
    }

    [Test]
    public void ARefusedCall_TakesNothing_SoTheIntervalStillEndsWhereTheProbeStarted()
    {
        var limiter = Limiter();
        limiter.Acquire("u1", "node.example");
        _time.Advance(TimeSpan.FromSeconds(9));
        Should.Throw<TooManyRequestsException>(() => limiter.Acquire("u1", "node.example"));

        _time.Advance(TimeSpan.FromSeconds(1));

        Should.NotThrow(() => limiter.Acquire("u1", "node.example"));
    }

    [Test]
    public void ExactlyOneProbeFitsTheInterval_NoMatterWhereItStarts()
    {
        var limiter = Limiter();
        limiter.Acquire("u1", "node.example");
        // The end of a fixed window and the start of the next would let a second probe through here
        _time.Advance(TimeSpan.FromSeconds(9.99));

        Should.Throw<TooManyRequestsException>(() => limiter.Acquire("u1", "node.example"));
    }

    [Test]
    public void TheLimitIsPerUserAndPerHost_AndHostsAreComparedWithoutCase()
    {
        var limiter = Limiter();
        limiter.Acquire("u1", "node.example");

        Should.NotThrow(() => limiter.Acquire("u2", "node.example"));
        Should.NotThrow(() => limiter.Acquire("u1", "other.example"));
        Should.Throw<TooManyRequestsException>(() => limiter.Acquire("u1", "NODE.example"));
    }

    [Test]
    public void TheIntervalIsTheSettingOfTheOperator_AtLeastOneSecond()
    {
        var limiter = Limiter(seconds: 0);
        limiter.Acquire("u1", "node.example");

        Should.Throw<TooManyRequestsException>(() => limiter.Acquire("u1", "node.example")).RetryAfterSeconds.ShouldBe(1);
        _time.Advance(TimeSpan.FromSeconds(1));
        Should.NotThrow(() => limiter.Acquire("u1", "node.example"));
    }
}
