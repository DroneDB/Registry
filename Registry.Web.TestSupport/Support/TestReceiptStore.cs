using System;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Registry.Web.Data;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.Adapters;

namespace Registry.Web.Test.Support;

/// <summary>
/// The upload receipt store of the hosts (<see cref="DatabaseUploadReceiptStore"/>) on a registry database of its own (a
/// SQLite file, so a request and the renewal of its hold use it at once). <see cref="Restarted"/> is a new store on the
/// same database: what a host that started again reads.
/// </summary>
public sealed class TestReceiptStore : IDisposable
{
    private readonly TestDb<RegistryContext> _db;
    private readonly ServiceProvider _services;
    private readonly IOptions<UploadSettings> _settings;
    private readonly TimeProvider? _time;

    public TestReceiptStore(UploadSettings? settings = null, TimeProvider? time = null)
    {
        _db = TestDb.CreateFile<RegistryContext>();
        _services = new ServiceCollection().AddScoped(_ => new RegistryContext(_db.Options)).BuildServiceProvider();
        _settings = Microsoft.Extensions.Options.Options.Create(settings ?? new UploadSettings());
        _time = time;
        Store = Restarted();
    }

    /// <summary>The store.</summary>
    public DatabaseUploadReceiptStore Store { get; }

    /// <summary>Another store on the same database, as a host that started again has.</summary>
    public DatabaseUploadReceiptStore Restarted() =>
        new(_services.GetRequiredService<IServiceScopeFactory>(), _settings, _time);

    /// <summary>A context on the database, to read the rows.</summary>
    public RegistryContext NewContext() => new(_db.Options);

    public void Dispose()
    {
        _services.Dispose();
        _db.Dispose();
    }
}
