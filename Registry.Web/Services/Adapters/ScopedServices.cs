using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Registry.Web.Services.Adapters;

/// <summary>
/// The one place a singleton (a Hangfire filter, the enqueuer, a startup tool, the record cache's shared computations)
/// asks the container for a scoped service for the length of one piece of work: the scope is made and ended here, so the
/// callers neither hold a scope nor ask the provider themselves.
/// </summary>
internal static class ScopedServices
{
    /// <summary>Runs <paramref name="work"/> with <typeparamref name="TService"/> of a new scope, which ends with it.</summary>
    public static async Task<TResult> RunAsync<TService, TResult>(this IServiceScopeFactory scopes,
        Func<TService, Task<TResult>> work) where TService : notnull
    {
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(work);

        using var scope = scopes.CreateScope();
        return await work(scope.ServiceProvider.GetRequiredService<TService>());
    }
}
