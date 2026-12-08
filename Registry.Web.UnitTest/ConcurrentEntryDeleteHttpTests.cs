using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Test.Support;
using Serilog.Core;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test;

/// <summary>
/// Two requests that delete the same path at once: both find it, one removes it, and the index refuses the removal of
/// the other ("No matching entries": libddb removes all the paths it is asked for or none). The loser gets the answer of
/// a path that is not there, as a delete that comes second does, and nothing is logged as an error. The two requests
/// meet inside the index lookup, after both found the path, so the race happens every run.
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~ConcurrentEntryDeleteHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class ConcurrentEntryDeleteHttpTests : IDisposable
{
    private const string Owner = "race-owner";
    private const string Org = "race-org";
    private const string RacedPath = "race.txt";

    // The answers of the two deletes: one removed the path, the other did not find it
    private static readonly int[] WinnerAndLoser = [204, 400];

    private readonly LogCapture _logs = new();
    private readonly object _gate = new();
    private readonly HashSet<string> _index = new(StringComparer.Ordinal);
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private string _folder = null!;
    private int _datasets;

    // The first lookup of the raced path by each of the two requests waits for the other one (a lookup of a background
    // service of the host, which has no request, does not count)
    private Barrier? _meeting;
    private readonly HashSet<string> _deletes = new(StringComparer.Ordinal);
    private IHttpContextAccessor _requests = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(null, services => services.AddSingleton<ILogEventSink>(_logs));
        ConfigureIndex(_factory.DdbWrapper);
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _requests = _factory.Services.GetRequiredService<IHttpContextAccessor>();
        var owner = await _factory.CreateUserAsync(Owner);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        Seed.Organization(context, Org, ownerId: owner.Id, isPublic: false);
        await context.SaveChangesAsync();
    }

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
        _meeting?.Dispose();
    }

    // A dataset whose index holds the raced file, on disk too
    private async Task<string> NewDatasetAsync()
    {
        var slug = $"race-ds-{++_datasets}";
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var organization = context.Organizations.Single(o => o.Slug == Org);
        var ds = Seed.Dataset(context, organization, slug);
        await context.SaveChangesAsync();

        _folder = scope.ServiceProvider.GetRequiredService<IDdbManager>().Get(Org, ds.InternalRef).DatasetFolderPath;
        await File.WriteAllTextAsync(Path.Combine(_folder, RacedPath), "raced");
        lock (_gate)
        {
            _index.Clear();
            _index.Add(RacedPath);
        }

        _meeting?.Dispose();
        _meeting = new Barrier(2);
        lock (_gate)
            _deletes.Clear();
        _logs.Clear();
        return slug;
    }

    private void ConfigureIndex(Mock<Registry.Adapters.Testing.FakeDdbWrapper> ddb)
    {
        ddb.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Throws(new DdbException("Key not found"));
        ddb.Setup(d => d.GetEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string ddbPath, string path) => Lookup(ddbPath, Relative(ddbPath, path)));
        ddb.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>()))
            .Returns((string _, EntryQuery query) =>
            {
                lock (_gate)
                    return _index.Where(p => p == (query.Path ?? string.Empty).Trim('/'))
                        .Select(p => new EntrySummary { Path = p, Type = EntryType.Generic, Hash = "h", Size = 5 })
                        .ToList();
            });
        // libddb's rule: a path that matches no entry refuses the whole removal
        ddb.Setup(d => d.Remove(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string ddbPath, string path) =>
            {
                lock (_gate)
                    if (!_index.Remove(Relative(ddbPath, path)))
                        throw new DdbException("No matching entries");
            });
        ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<string>(), It.IsAny<string[]>()))
            .Returns((string _, string[] paths) => paths
                .Select(p => new EntryBuildArtifacts { Path = p, Exists = true, Hash = "h", Type = EntryType.Generic })
                .ToArray());
    }

    // Whether this lookup is the first of one of the first two delete requests of the case
    private bool IsFirstLookupOfADelete()
    {
        var request = _requests.HttpContext;
        if (request == null || !HttpMethods.IsDelete(request.Request.Method))
            return false;

        lock (_gate)
            return _deletes.Count < 2 && _deletes.Add(request.TraceIdentifier);
    }

    private Entry? Lookup(string ddbPath, string path)
    {
        // Both requests find the path before either removes it
        if (path == RacedPath && ddbPath == _folder && IsFirstLookupOfADelete())
            _meeting!.SignalAndWait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the two requests did not meet");

        lock (_gate)
            return _index.Contains(path)
                ? new Entry { Path = path, Type = EntryType.Generic, Hash = "h", Size = 5, ModifiedTime = DateTime.UtcNow }
                : null;
    }

    private static string Relative(string ddbPath, string path) =>
        (Path.IsPathRooted(path) ? Path.GetRelativePath(ddbPath, path) : path).Replace('\\', '/').Trim('/');

    private async Task<(int Status, string Body)> SendAsync(HttpMethod method, string url, string field, string value)
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>(field, value)])
        };
        request.AsUser(Owner);
        using var response = await _client.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    [Test]
    public async Task TwoDeletesOfOnePath_TheLoserGetsThePathNotFound_AndNoErrorIsLogged()
    {
        var ds = await NewDatasetAsync();
        var url = $"/orgs/{Org}/ds/{ds}/obj";

        var answers = await Task.WhenAll(SendAsync(HttpMethod.Delete, url, "path", RacedPath),
            SendAsync(HttpMethod.Delete, url, "path", RacedPath));

        answers.Select(a => a.Status).Order().ToArray().ShouldBe(WinnerAndLoser,
            string.Join(" | ", answers.Select(a => a.Body)));
        var loser = answers.Single(a => a.Status == 400).Body;
        JsonNode.Parse(loser)!["detail"]!.GetValue<string>().ShouldBe($"Path '{RacedPath}' not found in dataset");
        _logs.AtLeast(LogLevel.Error).ShouldBeEmpty(string.Join(Environment.NewLine,
            _logs.AtLeast(LogLevel.Error).Select(r => r.Message)));
        File.Exists(Path.Combine(_folder, RacedPath)).ShouldBeFalse();
    }

    [Test]
    public async Task TwoBatchDeletesOfOnePath_TheLoserReportsThePathNotFound()
    {
        var ds = await NewDatasetAsync();
        var url = $"/orgs/{Org}/ds/{ds}/obj/batch";

        var answers = await Task.WhenAll(SendAsync(HttpMethod.Delete, url, "paths", RacedPath),
            SendAsync(HttpMethod.Delete, url, "paths", RacedPath));

        answers.ShouldAllBe(a => a.Status == 200);
        var bodies = answers.Select(a => JsonNode.Parse(a.Body)!).ToArray();
        bodies.Count(b => b["deleted"]!.AsArray().Count == 1).ShouldBe(1, string.Join(" | ", answers.Select(a => a.Body)));
        var loser = bodies.Single(b => b["deleted"]!.AsArray().Count == 0);
        loser["failed"]![RacedPath]!.GetValue<string>().ShouldBe("Path not found in dataset");
        // Not a failure of the delete: the path was gone
        _logs.AtLeast(LogLevel.Warning).ShouldNotContain(r => r.Message.Contains("Failed to delete"));
    }
}
