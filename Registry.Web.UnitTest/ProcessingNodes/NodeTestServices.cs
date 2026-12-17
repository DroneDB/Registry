using System.Threading;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>The services that find a node by its id, as the hosts register them, over test settings and a context a test registers.</summary>
internal static class NodeTestServices
{
    /// <summary>
    /// Registers the resolver and what it needs (the configured nodes, the URL rules, the feature switch, the store, a protector
    /// on a key ring of its own): the caller registers the <c>RegistryContext</c> (scoped) and, for a tool, the scope factory comes with the provider.
    /// </summary>
    public static IServiceCollection AddNodeResolution(this IServiceCollection services,
        IOptions<ProcessingPlatformSettings> platform)
    {
        services.AddSingleton(platform);
        services.AddSingleton<NodeOdxNodeRegistry>();
        services.AddSingleton<UserNodeAvailability>();
        services.AddSingleton<NodeUrlPolicy>();
        services.AddSingleton<INodeCredentialProtector>(new NodeCredentialProtector(new EphemeralDataProtectionProvider()));
        services.AddScoped<OrganizationNodeStore>();
        services.AddScoped<UserNodeCredentialStore>();
        services.AddScoped<ProcessingNodeResolver>();
        services.AddScoped<NodeVerificationWriter>();
        return services;
    }
}

/// <summary>A clock a test moves by hand: it never advances by itself, so a limit that depends on time is tested without waiting.</summary>
internal sealed class ManualTimeProvider : System.TimeProvider
{
    private long _ticks;

    public override long TimestampFrequency => 1000;

    public override long GetTimestamp() => Interlocked.Read(ref _ticks);

    /// <summary>Moves the clock forward.</summary>
    public void Advance(System.TimeSpan by) => Interlocked.Add(ref _ticks, (long)(by.TotalSeconds * TimestampFrequency));
}
