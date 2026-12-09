using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Registry.Web.Hosting;

/// <summary>
/// The hosted service of a Hangfire server (Hangfire's <c>BackgroundJobServerHostedService</c>, <see cref="Inner"/>),
/// stopped as Hangfire stops it, with one difference. A Hangfire server gets its stop signal when the application starts
/// stopping and ends within its own <c>ShutdownTimeout</c>; the host then waits for it with its stop token. When the
/// shutdown timeout of the host ran out before (the web server waited for responses still in flight), that wait throws
/// <see cref="OperationCanceledException"/> at once, even for a server that stopped long ago, and the host reported the
/// stop as "One or more hosted services failed to stop". That cancellation is the host no longer waiting: a warning,
/// and the stop goes on. Any other failure of the stop, and a cancellation the host did not ask for, is still thrown.
/// </summary>
public sealed class JobServerHostedService : IHostedService, IDisposable
{
    private readonly ILogger<JobServerHostedService> _logger;

    public JobServerHostedService(IHostedService inner, ILogger<JobServerHostedService> logger)
    {
        Inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Hangfire's hosted service of the server.</summary>
    public IHostedService Inner { get; }

    public Task StartAsync(CancellationToken cancellationToken) => Inner.StartAsync(cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Inner.StopAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("The shutdown timeout of the host ran out before it stopped a Hangfire server: the " +
                               "server had its stop signal when the application started stopping, and ends its " +
                               "jobs within its own shutdown timeout");
        }
    }

    // The container does not track the server it did not create (this service creates it): it goes with this one
    public void Dispose() => (Inner as IDisposable)?.Dispose();

    /// <summary>
    /// Wraps each hosted service registered in <paramref name="services"/> from index <paramref name="first"/> on (the
    /// ones <c>AddHangfireServer</c> just added) in a <see cref="JobServerHostedService"/>, with the same lifetime.
    /// </summary>
    internal static void WrapFrom(IServiceCollection services, int first)
    {
        for (var i = first; i < services.Count; i++)
        {
            var descriptor = services[i];
            if (descriptor.ServiceType != typeof(IHostedService))
                continue;

            services[i] = ServiceDescriptor.Describe(typeof(IHostedService),
                sp => ActivatorUtilities.CreateInstance<JobServerHostedService>(sp, Create(descriptor, sp)),
                descriptor.Lifetime);
        }
    }

    private static IHostedService Create(ServiceDescriptor descriptor, IServiceProvider sp) =>
        (IHostedService)(descriptor.ImplementationFactory?.Invoke(sp)
                         ?? descriptor.ImplementationInstance
                         ?? ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!));
}
