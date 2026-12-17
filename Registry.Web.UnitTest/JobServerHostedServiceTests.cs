using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Web.Hosting;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// The stop of a Hangfire server by the host: Hangfire's wait for its server throws at once when the host's stop token
/// is cancelled (the shutdown timeout of the host ran out before the stop reached it), even for a server that stopped
/// long ago, and the host then failed its whole stop. That cancellation is a warning; any other failure is still thrown.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~JobServerHostedServiceTests"
/// </summary>
[TestFixture]
public sealed class JobServerHostedServiceTests
{
    [Test]
    public async Task AStopTheHostNoLongerWaitsFor_IsAWarning_NotAFailure()
    {
        var inner = new Mock<IHostedService>();
        inner.Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => Task.FromCanceled(ct));
        var logger = new Mock<ILogger<JobServerHostedService>>();
        using var timedOut = new CancellationTokenSource();
        await timedOut.CancelAsync();

        await Should.NotThrowAsync(() => new JobServerHostedService(inner.Object, logger.Object).StopAsync(timedOut.Token));

        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), null,
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Test]
    public async Task AnotherFailureOfTheStop_IsStillThrown()
    {
        var inner = new Mock<IHostedService>();
        inner.Setup(s => s.StopAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("storage gone"));
        using var timedOut = new CancellationTokenSource();
        await timedOut.CancelAsync();

        (await Should.ThrowAsync<InvalidOperationException>(() =>
                new JobServerHostedService(inner.Object, NullLogger<JobServerHostedService>.Instance)
                    .StopAsync(timedOut.Token)))
            .Message.ShouldBe("storage gone");
    }

    [Test]
    public async Task ACancellationTheHostDidNotAskFor_IsStillThrown()
    {
        var inner = new Mock<IHostedService>();
        inner.Setup(s => s.StopAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());

        await Should.ThrowAsync<OperationCanceledException>(() =>
            new JobServerHostedService(inner.Object, NullLogger<JobServerHostedService>.Instance)
                .StopAsync(CancellationToken.None));
    }

    [Test]
    public async Task StartAndDispose_GoToTheServer()
    {
        var inner = new Mock<IHostedService>();
        var disposable = inner.As<IDisposable>();
        var service = new JobServerHostedService(inner.Object, NullLogger<JobServerHostedService>.Instance);

        await service.StartAsync(CancellationToken.None);
        service.Dispose();

        inner.Verify(s => s.StartAsync(CancellationToken.None), Times.Once);
        disposable.Verify(d => d.Dispose(), Times.Once);
    }

    [Test]
    public void WrapFrom_WrapsTheHostedServicesAddedAfterTheIndex_WithTheirLifetime()
    {
        var before = new Mock<IHostedService>().Object;
        var server = new Mock<IHostedService>().Object;
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(before);
        var first = services.Count;
        services.AddSingleton<IDisposable>(new Mock<IDisposable>().Object);
        services.AddTransient(_ => server);

        JobServerHostedService.WrapFrom(services, first);

        services.Last().Lifetime.ShouldBe(ServiceLifetime.Transient);
        using var provider = services.BuildServiceProvider();
        var hosted = provider.GetServices<IHostedService>().ToArray();
        hosted[0].ShouldBeSameAs(before);
        hosted[1].ShouldBeOfType<JobServerHostedService>().Inner.ShouldBeSameAs(server);
    }
}
