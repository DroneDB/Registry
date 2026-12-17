using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;

namespace Registry.Web.Test.Support;

/// <summary>
/// The scopes of the record cache's shared computations in a test that builds its services by hand: every scope serves
/// the instance last added for each type (the one under test, with the collaborators the test gave it). A type never
/// added is not served, so a computation that needs it fails as it would in a host that does not register it.
/// </summary>
public sealed class TestScopes : IServiceScopeFactory, IServiceProvider
{
    private readonly ConcurrentDictionary<Type, object> _services = new();

    /// <summary>Serves <paramref name="service"/> as <typeparamref name="T"/> from now on, and returns it.</summary>
    public T Add<T>(T service) where T : class
    {
        _services[typeof(T)] = service;
        return service;
    }

    public IServiceScope CreateScope() => new Scope(this);

    public object? GetService(Type serviceType) => _services.GetValueOrDefault(serviceType);

    // The instances belong to the test: a scope disposes none of them
    private sealed class Scope(IServiceProvider services) : IServiceScope
    {
        public IServiceProvider ServiceProvider => services;

        public void Dispose()
        {
        }
    }
}
