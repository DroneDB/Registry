using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using MySqlConnector;
using NUnit.Framework;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Hosting;
using Registry.Web.Test.Support;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Two requests that create a dataset, or an organization, with one slug at once: both find the slug free, the database
/// takes the first and refuses the second on its unique key. The second gets the answer of a slug that is taken (the
/// dataset: 400, the organization: 409, both at the slug field), as a request that comes second does, and the server
/// logs no error: EF Core's line about the refused save is not one (the code answers it). The race is made every run by
/// saving the competing row right before the request's own save.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~UniqueSlugRaceHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class UniqueSlugRaceHttpTests : IDisposable
{
    private const string Owner = "slugrace-owner";
    private const string Org = "slugrace-org";

    private readonly LogCapture _logs = new();
    private readonly Competitor _competitor = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(null, services =>
        {
            services.AddSingleton<ILogEventSink>(_logs);
            services.AddSingleton<ISaveChangesInterceptor>(_competitor);
        });
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _competitor.Services = _factory.Services;
        // The index of a new dataset: no meta yet, its name written
        _factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Throws(new DdbException("Key not found"));
        _factory.DdbWrapper.Setup(d => d.MetaSet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string _, string key, string data, string? _) => new Meta
            {
                Id = key, Data = JsonDocument.Parse(JsonSerializer.Serialize(data)).RootElement.Clone(),
                ModifiedTime = DateTime.UtcNow
            });
        var owner = await _factory.CreateUserAsync(Owner);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        await context.SaveChangesAsync();
    }

    [SetUp]
    public void SetUp() => _logs.Clear();

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    private async Task<(int Status, JsonObject Problem)> PostAsync(string url, params (string Key, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)))
        };
        request.AsUser(Owner);
        using var response = await _client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return ((int)response.StatusCode, JsonNode.Parse(body)!.AsObject());
    }

    // The errors a request can log: EF Core's about the database, the API's about a request (the start-up tasks of the
    // host log their own, about the fixture's index, whenever they run)
    private List<LogRecord> RequestErrors() => _logs.AtLeast(LogLevel.Error)
        .Where(r => r.Category.StartsWith("Microsoft.EntityFrameworkCore", StringComparison.Ordinal) ||
                    r.Category.StartsWith("Registry.Web.Utilities.Api", StringComparison.Ordinal))
        .ToList();

    private string Errors() => string.Join(Environment.NewLine,
        RequestErrors().Select(r => r.Category + ": " + r.Message + " " + r.Exception));

    private void ShouldHaveLoggedNoError() => RequestErrors().ShouldBeEmpty(Errors());

    [Test]
    public async Task ADatasetCreationThatLosesTheRaceForItsSlug_Is400AtTheSlug_AndLogsNoError()
    {
        _competitor.Arm<Dataset>(d => d.Slug == "raced-ds", context => context.Datasets.Add(new Dataset
        {
            Slug = "raced-ds", InternalRef = Guid.NewGuid(), CreationDate = DateTime.UtcNow,
            Organization = context.Organizations.Single(o => o.Slug == Org)
        }));

        var (status, problem) = await PostAsync($"/orgs/{Org}/ds", ("slug", "raced-ds"), ("name", "Raced"));

        status.ShouldBe(400, problem.ToJsonString() + Environment.NewLine + Errors());
        _competitor.Inserted.ShouldBeTrue("the competing dataset was saved between the check and the save");
        problem["detail"]!.GetValue<string>().ShouldBe("Dataset with this slug already exists");
        problem["errors"]!["slug"]!.AsArray().ShouldNotBeEmpty();
        ShouldHaveLoggedNoError();
    }

    [Test]
    public async Task AnOrganizationCreationThatLosesTheRaceForItsSlug_Is409AtTheSlug_AndLogsNoError()
    {
        _competitor.Arm<Organization>(o => o.Slug == "raced-org", context => context.Organizations.Add(new Organization
        {
            Slug = "raced-org", Name = "Competitor", CreationDate = DateTime.UtcNow
        }));

        var (status, problem) = await PostAsync("/orgs", ("slug", "raced-org"), ("name", "Raced"), ("isPublic", "false"));

        status.ShouldBe(409, problem.ToJsonString() + Environment.NewLine + Errors());
        _competitor.Inserted.ShouldBeTrue("the competing organization was saved between the check and the save");
        problem["detail"]!.GetValue<string>().ShouldBe("The organization already exists");
        problem["errors"]!["slug"]!.AsArray().ShouldNotBeEmpty();
        ShouldHaveLoggedNoError();
    }

    [Test]
    public void AUniqueKeyViolation_IsToldOnBothProviders()
    {
        UniqueKeyViolation.Is(new DbUpdateException("save", new SqliteException("UNIQUE constraint failed", 19, 2067)))
            .ShouldBeTrue();
        UniqueKeyViolation.Is(new DbUpdateException("save", new SqliteException("PRIMARY KEY failed", 19, 1555)))
            .ShouldBeTrue();
        UniqueKeyViolation.Is(new DbUpdateException("save", MySqlError(MySqlErrorCode.DuplicateKeyEntry)))
            .ShouldBeTrue();

        // A broken foreign key, a lock, any other failure: not a lost race for a unique value
        UniqueKeyViolation.Is(new DbUpdateException("save", new SqliteException("FOREIGN KEY failed", 19, 787)))
            .ShouldBeFalse();
        UniqueKeyViolation.Is(new DbUpdateException("save", new SqliteException("database is locked", 5, 5)))
            .ShouldBeFalse();
        UniqueKeyViolation.Is(new DbUpdateException("save", MySqlError(MySqlErrorCode.LockDeadlock))).ShouldBeFalse();
        UniqueKeyViolation.Is(new InvalidOperationException("other")).ShouldBeFalse();
        UniqueKeyViolation.Is(null).ShouldBeFalse();
    }

    [TestCase("Microsoft.EntityFrameworkCore.Update", true, true)]
    [TestCase("Microsoft.EntityFrameworkCore.Database.Command", true, true)]
    [TestCase("Microsoft.EntityFrameworkCore.Update", false, false)]
    [TestCase("Registry.Web.Utilities.ApiExceptionHandler", true, false)]
    public void TheLogFilter_DropsOnlyTheLineOfEntityFrameworkAboutALostRace(string category, bool uniqueKey,
        bool dropped)
    {
        Exception exception = new DbUpdateException("save",
            uniqueKey ? new SqliteException("UNIQUE constraint failed", 19, 2067) : new SqliteException("disk I/O error", 10, 10));
        var logEvent = new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Error, exception,
            new MessageTemplateParser().Parse("An exception occurred"),
            [new LogEventProperty(Constants.SourceContextPropertyName, new ScalarValue(category))]);

        UniqueKeyRaceLogFilter.IsEntityFrameworkLineOfALostRace(logEvent).ShouldBe(dropped);
    }

    // MySqlConnector makes its exceptions itself: the one with the server's error code, as a refused save carries it
    private static MySqlException MySqlError(MySqlErrorCode code)
    {
        var constructor = typeof(MySqlException).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic)
            .First(c => c.GetParameters() is [{ ParameterType: var first }, { ParameterType: var second }] &&
                        first == typeof(MySqlErrorCode) && second == typeof(string));
        return (MySqlException)constructor.Invoke([code, "server error"]);
    }

    /// <summary>
    /// Saves a competing row once, right before the first save of the Registry database that adds a row
    /// <see cref="Arm{T}"/> names: the other request that took the slug between the check and the save.
    /// </summary>
    private sealed class Competitor : SaveChangesInterceptor
    {
        private Func<DbContext, bool>? _matches;
        private Action<RegistryContext>? _insert;

        public bool Inserted { get; private set; }

        public IServiceProvider? Services { get; set; }

        public void Arm<T>(Func<T, bool> added, Action<RegistryContext> insert) where T : class
        {
            Inserted = false;
            _insert = insert;
            _matches = context => context.ChangeTracker.Entries<T>()
                .Any(e => e.State == EntityState.Added && added(e.Entity));
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is RegistryContext context && _matches != null && _insert != null &&
                _matches(context))
            {
                var insert = _insert;
                _matches = null;
                _insert = null;

                // A context of its own, as another request has
                using var scope = Services!.CreateScope();
                var other = scope.ServiceProvider.GetRequiredService<RegistryContext>();
                insert(other);
                await other.SaveChangesAsync(cancellationToken);
                Inserted = true;
            }

            return result;
        }
    }
}
