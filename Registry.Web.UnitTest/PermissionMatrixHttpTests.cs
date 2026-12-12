using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Registry.Common;
using Registry.Ports;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Identity;
using Registry.Web.Identity.Models;
using Registry.Web.Models;
using Registry.Web.Test.Support;
using Registry.Web.Utilities.Auth;
using Serilog.Core;
using Shouldly;
using Entry = Registry.Ports.DroneDB.Entry;

namespace Registry.Web.Test;

/// <summary>
/// The permission matrix through HTTP, on the real access rules (no mocked <c>RequestAccess</c>): every action of the
/// matrix has a route, and each route answers 2xx exactly to the callers the matrix and the rules that are not levels
/// let in, and 403 (401 to a caller with no session) to the others. The expected lowest level of every row is written
/// in <see cref="PermissionMatrixTable"/> from the table of the permission matrix, not read from the code under test.
/// <list type="bullet">
/// <item>Callers: a signed-out visitor and a signed-in outsider (both on a public dataset), a member of each level, the
/// owner, a server administrator and a deactivated Admin member.</item>
/// <item>The refusal of a deactivated account is a 403 with <c>sessionEnded: true</c> and no other detail.</item>
/// <item>The routes that changed: a delete needs the right to delete; a transfer that removes its source needs it on the
/// source; an organization is edited and deleted by its administrators only; a refused delete or edit is logged.</item>
/// </list>
/// Run: dotnet test Registry.Web.UnitTest --filter "FullyQualifiedName~PermissionMatrixHttpTests"
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed class PermissionMatrixHttpTests : IDisposable
{
    private const string OwnerUser = "pmx-owner";
    private const string ReadOnlyUser = "pmx-readonly";
    private const string ReadWriteUser = "pmx-readwrite";
    private const string ReadWriteDeleteUser = "pmx-readwritedelete";
    private const string AdminMemberUser = "pmx-adminmember";
    private const string ServerAdminUser = "pmx-serveradmin";
    private const string OutsiderUser = "pmx-outsider";
    private const string DeactivatedUser = "pmx-deactivated";
    private const string PublicOwnerUser = "pmx-publicowner";
    private const string NewMemberUser = "pmx-newmember";

    private readonly LogCapture _logs = new();
    private readonly Dictionary<string, string> _ids = [];
    private readonly Dictionary<string, Dictionary<string, EntryType>> _indexes = [];
    private readonly HashSet<string> _publicRefs = [];
    private readonly object _gate = new();
    private RegistryWebFactory _factory = null!;
    private HttpClient _client = null!;
    private int _cases;

    /// <summary>Who asks.</summary>
    public enum Actor
    {
        Visitor,
        Outsider,
        ReadOnly,
        ReadWrite,
        ReadWriteDelete,
        AdminMember,
        Owner,
        ServerAdmin,
        Deactivated
    }

    // A transfer to another dataset also writes to the destination: the lowest level of the route is the higher of the
    // two (the destination is a dataset of the same organization)
    private static readonly HashSet<string> WritesToADestination = ["entry.copyToDataset", "entry.deleteSource"];

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _factory = new RegistryWebFactory(
            new Dictionary<string, string>
            {
                ["Serilog:LevelSwitches:$controlSwitch"] = "Information",
                ["AppSettings:EnableOrganizationMemberManagement"] = "true"
            },
            services => services.AddSingleton<ILogEventSink>(_logs));

        ConfigureIndex(_factory.DdbWrapper);
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var name in new[]
                 {
                     OwnerUser, ReadOnlyUser, ReadWriteUser, ReadWriteDeleteUser, AdminMemberUser, OutsiderUser,
                     DeactivatedUser, PublicOwnerUser, NewMemberUser
                 })
            _ids[name] = (await _factory.CreateUserAsync(name)).Id;
        _ids[ServerAdminUser] = (await _factory.CreateUserAsync(ServerAdminUser, isAdmin: true)).Id;

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        await users.AddToRoleAsync((await users.FindByNameAsync(DeactivatedUser))!, ApplicationDbContext.DeactivatedRoleName);
    }

    [SetUp]
    public void SetUp() => _logs.Clear();

    public void Dispose()
    {
        _client?.Dispose();
        _factory?.Dispose();
    }

    #region The index of the datasets

    // An index in memory, by dataset folder: what the routes below read and change. Files are on disk too, where a
    // route moves or deletes them
    private void ConfigureIndex(Mock<Registry.Adapters.Testing.FakeDdbWrapper> ddb)
    {
        ddb.Setup(d => d.MetaGet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string ddbPath, string key, string? _) =>
                key == "visibility" && IsPublic(ddbPath)
                    ? $$"""{"data":{{(int)Visibility.Public}},"id":"visibility","mtime":0}"""
                    : throw new DdbException("Key not found"));
        ddb.Setup(d => d.MetaSet(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>()))
            .Returns((string _, string key, string data, string? _) => new Meta
            {
                Id = key, Data = JsonDocument.Parse(JsonSerializer.Serialize(data)).RootElement.Clone(),
                ModifiedTime = DateTime.UtcNow
            });
        ddb.Setup(d => d.Info(It.IsAny<string>(), false, 0, false))
            .Returns((string path, bool _, int _, bool _) =>
            [
                new Entry
                {
                    Path = "file://" + path.Replace('\\', '/'), Type = EntryType.DroneDB,
                    Properties = new Dictionary<string, JsonElement> { ["entries"] = JsonSerializer.SerializeToElement(0) }
                }
            ]);
        ddb.Setup(d => d.GetEntry(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string ddbPath, string path) => Lookup(ddbPath, path));
        ddb.Setup(d => d.ListEntrySummaries(It.IsAny<string>(), It.IsAny<EntryQuery>()))
            .Returns((string ddbPath, EntryQuery q) => List(ddbPath, q));
        ddb.Setup(d => d.Add(It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<bool>()))
            .Returns((string ddbPath, string[] paths, bool _) =>
            {
                foreach (var path in paths)
                    Index(ddbPath)[Relative(ddbPath, path)] =
                        Directory.Exists(path) ? EntryType.Directory : EntryType.Generic;
                return [];
            });
        ddb.Setup(d => d.AddWithHints(It.IsAny<string>(), It.IsAny<IReadOnlyList<AddItem>>(), It.IsAny<bool>()))
            .Returns((string ddbPath, IReadOnlyList<AddItem> items, bool _) =>
            {
                foreach (var item in items)
                    Index(ddbPath)[Relative(ddbPath, item.Path)] = EntryType.Generic;
                return new BatchAddResult
                {
                    Entries = items.Select(i => new BatchAddedEntry
                    {
                        Path = Relative(ddbPath, i.Path), Hash = i.Hint?.Sha256 ?? "h", Size = i.Hint?.Size ?? 0,
                        Type = EntryType.Generic, Status = "added"
                    }).ToList()
                };
            });
        ddb.Setup(d => d.Remove(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string ddbPath, string path) => Drop(ddbPath, Relative(ddbPath, path)));
        ddb.Setup(d => d.Remove(It.IsAny<string>(), It.IsAny<string[]>()))
            .Callback((string ddbPath, string[] paths) =>
            {
                foreach (var path in paths)
                    Drop(ddbPath, Relative(ddbPath, path));
            });
        ddb.Setup(d => d.MoveEntry(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string ddbPath, string source, string dest) =>
            {
                lock (_gate)
                {
                    var index = Index(ddbPath);
                    var type = index[source];
                    Drop(ddbPath, source);
                    index[dest] = type;
                }
            });
        // Plain files: nothing to build and nothing to copy
        ddb.Setup(d => d.GetBuildArtifacts(It.IsAny<string>(), It.IsAny<string[]>()))
            .Returns((string _, string[] paths) => paths
                .Select(p => new EntryBuildArtifacts { Path = p, Exists = true, Hash = "h", Type = EntryType.Generic })
                .ToArray());
    }

    private bool IsPublic(string ddbPath)
    {
        lock (_gate)
            return _publicRefs.Any(ddbPath.Contains);
    }

    private Dictionary<string, EntryType> Index(string ddbPath)
    {
        lock (_gate)
        {
            if (!_indexes.TryGetValue(ddbPath, out var index))
                _indexes[ddbPath] = index = [];
            return index;
        }
    }

    private static string Relative(string ddbPath, string path) =>
        (Path.IsPathRooted(path) ? Path.GetRelativePath(ddbPath, path) : path).Replace('\\', '/').Trim('/');

    private Entry? Lookup(string ddbPath, string path)
    {
        lock (_gate)
            return Index(ddbPath).TryGetValue(Relative(ddbPath, path), out var type)
                ? new Entry { Path = Relative(ddbPath, path), Type = type, Hash = "h", Size = 3, ModifiedTime = DateTime.UtcNow }
                : null;
    }

    private List<EntrySummary> List(string ddbPath, EntryQuery query)
    {
        var folder = (query.Path ?? string.Empty).Trim('/');
        lock (_gate)
            return Index(ddbPath)
                .Where(e => folder.Length == 0
                    ? query.Recursive || !e.Key.Contains('/')
                    : e.Key.StartsWith(folder + "/", StringComparison.Ordinal) &&
                      (query.Recursive || !e.Key[(folder.Length + 1)..].Contains('/')) || e.Key == folder)
                .Select(e => new EntrySummary
                {
                    Path = e.Key, Type = e.Value, Hash = e.Value == EntryType.Directory ? string.Empty : "h", Size = 3,
                    ModifiedTime = DateTime.UtcNow
                }).ToList();
    }

    private void Drop(string ddbPath, string path)
    {
        lock (_gate)
        {
            var index = Index(ddbPath);
            foreach (var key in index.Keys.Where(k => k == path || k.StartsWith(path + "/", StringComparison.Ordinal)).ToList())
                index.Remove(key);
        }
    }

    #endregion

    #region The world of a case

    // An organization of its own (so no case depends on another): the owner, a member of each level, a deactivated Admin
    // member, a public dataset with a file and a folder with a file, and a second dataset to transfer to
    private sealed record World(string Org, string Ds, string Other, string DsFolder, string OtherFolder);

    private async Task<World> NewWorldAsync()
    {
        var number = ++_cases;
        var org = $"pmx-org-{number}";
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var organization = Seed.Organization(context, org, ownerId: _ids[OwnerUser], isPublic: false);
        var ds = Seed.Dataset(context, organization, "pmx-ds");
        var other = Seed.Dataset(context, organization, "pmx-other");
        foreach (var (user, level) in new[]
                 {
                     (ReadOnlyUser, OrganizationPermissions.ReadOnly), (ReadWriteUser, OrganizationPermissions.ReadWrite),
                     (ReadWriteDeleteUser, OrganizationPermissions.ReadWriteDelete),
                     (AdminMemberUser, OrganizationPermissions.Admin), (DeactivatedUser, OrganizationPermissions.Admin)
                 })
            context.OrganizationsUsers.Add(new OrganizationUser
            {
                Organization = organization, OrganizationSlug = org, UserId = _ids[user], Permissions = level,
                GrantedAt = DateTime.UtcNow, GrantedBy = _ids[OwnerUser]
            });
        await context.SaveChangesAsync();

        lock (_gate)
        {
            _publicRefs.Add(ds.InternalRef.ToString());
            _publicRefs.Add(other.InternalRef.ToString());
        }

        var ddbs = scope.ServiceProvider.GetRequiredService<IDdbManager>();
        var folder = ddbs.Get(org, ds.InternalRef).DatasetFolderPath;
        var otherFolder = ddbs.Get(org, other.InternalRef).DatasetFolderPath;
        var world = new World(org, ds.Slug, other.Slug, folder, otherFolder);

        PutFile(world.DsFolder, "a.txt", "a");
        PutFolder(world.DsFolder, "dir");
        PutFile(world.DsFolder, "dir/inner.txt", "inner");
        return world;
    }

    private void PutFile(string datasetFolder, string path, string content)
    {
        var local = Path.Combine(datasetFolder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(local)!);
        File.WriteAllText(local, content);
        Index(datasetFolder)[path] = EntryType.Generic;
    }

    private void PutFolder(string datasetFolder, string path)
    {
        Directory.CreateDirectory(Path.Combine(datasetFolder, path));
        Index(datasetFolder)[path] = EntryType.Directory;
    }

    private bool Indexed(string datasetFolder, string path)
    {
        lock (_gate)
            return Index(datasetFolder).ContainsKey(path);
    }

    private static bool OnDisk(string datasetFolder, string path) =>
        File.Exists(Path.Combine(datasetFolder, path)) || Directory.Exists(Path.Combine(datasetFolder, path));

    private async Task<bool> OrganizationExistsAsync(string slug)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RegistryContext>().Organizations.AnyAsync(o => o.Slug == slug);
    }

    private async Task<int> DatasetCountAsync(string orgSlug)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RegistryContext>().Datasets
            .CountAsync(d => d.Organization.Slug == orgSlug);
    }

    private async Task<Organization> LoadOrganizationAsync(string slug)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<RegistryContext>().Organizations.AsNoTracking()
            .SingleAsync(o => o.Slug == slug);
    }

    #endregion

    #region Requests

    private sealed record Row(PermissionAction Action, string Route, Func<World, HttpRequestMessage> Request);

    private static HttpRequestMessage Form(HttpMethod method, string url, params (string Key, string Value)[] fields) =>
        new(method, url)
        {
            Content = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)))
        };

    private static string Ds(World w) => $"/orgs/{w.Org}/ds/{w.Ds}";

    private static HttpRequestMessage Upload(World w)
    {
        var content = new MultipartFormDataContent { { new StringContent("up.txt"), "path" } };
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("uploaded")), "file", "up.txt");
        return new HttpRequestMessage(HttpMethod.Post, Ds(w) + "/obj") { Content = content };
    }

    private static HttpRequestMessage Transfer(World w, bool keepSource, string path = "a.txt") =>
        Form(HttpMethod.Post, Ds(w) + "/transfer", ("sourcePath", path), ("destOrgSlug", w.Org),
            ("destDsSlug", w.Other), ("keepSource", keepSource ? "true" : "false"));

    // One route for each row of the matrix
    private static readonly Row[] Rows =
    [
        new(PermissionMatrix.DatasetRead, "GET dataset", w => new HttpRequestMessage(HttpMethod.Get, Ds(w))),
        new(PermissionMatrix.EntryCopyToDataset, "POST transfer keepSource=true", w => Transfer(w, keepSource: true)),
        new(PermissionMatrix.TaskRead, "GET tasks", w => new HttpRequestMessage(HttpMethod.Get, Ds(w) + "/tasks")),
        new(PermissionMatrix.DatasetCreate, "POST dataset", w => Form(HttpMethod.Post, $"/orgs/{w.Org}/ds",
            ("slug", "pmx-created"), ("name", "Created"), ("visibility", "1"))),
        new(PermissionMatrix.EntryUpload, "POST obj (file)", Upload),
        new(PermissionMatrix.EntryCreateFolder, "POST obj (folder)", w => new HttpRequestMessage(HttpMethod.Post, Ds(w) + "/obj")
        {
            Content = new MultipartFormDataContent { { new StringContent("newfolder"), "path" } }
        }),
        new(PermissionMatrix.EntryEdit, "POST meta/set", w =>
            Form(HttpMethod.Post, Ds(w) + "/meta/set", ("key", "pmxkey"), ("data", "\"value\""))),
        new(PermissionMatrix.EntryMove, "PUT obj", w =>
            Form(HttpMethod.Put, Ds(w) + "/obj", ("source", "a.txt"), ("dest", "b.txt"))),
        new(PermissionMatrix.EntryBuild, "POST build", w => Form(HttpMethod.Post, Ds(w) + "/build", ("path", "a.txt"))),
        new(PermissionMatrix.DatasetEdit, "PUT dataset", w =>
            Form(HttpMethod.Put, Ds(w), ("name", "Renamed"), ("visibility", "2"))),
        new(PermissionMatrix.EntryDelete, "DELETE obj", w => Form(HttpMethod.Delete, Ds(w) + "/obj", ("path", "a.txt"))),
        new(PermissionMatrix.EntryDeleteSource, "POST transfer keepSource=false", w => Transfer(w, keepSource: false)),
        new(PermissionMatrix.DatasetDelete, "DELETE dataset", w => new HttpRequestMessage(HttpMethod.Delete, Ds(w))),
        new(PermissionMatrix.OrganizationEdit, "PUT organization", w =>
            Form(HttpMethod.Put, $"/orgs/{w.Org}", ("name", "Renamed org"), ("description", "changed"), ("isPublic", "true"))),
        new(PermissionMatrix.OrganizationManageMembers, "POST member", w =>
            new HttpRequestMessage(HttpMethod.Post, $"/orgs/{w.Org}/members")
            {
                Content = JsonContent.Create(new { userName = NewMemberUser, permissions = 0 })
            }),
        new(PermissionMatrix.OrganizationDelete, "DELETE organization", w =>
            new HttpRequestMessage(HttpMethod.Delete, $"/orgs/{w.Org}"))
    ];

    private async Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, Actor? actor)
    {
        using (request)
        {
            switch (actor)
            {
                case null or Actor.Visitor:
                    break;
                case Actor.Outsider:
                    request.AsUser(OutsiderUser);
                    break;
                case Actor.ReadOnly:
                    request.AsUser(ReadOnlyUser);
                    break;
                case Actor.ReadWrite:
                    request.AsUser(ReadWriteUser);
                    break;
                case Actor.ReadWriteDelete:
                    request.AsUser(ReadWriteDeleteUser);
                    break;
                case Actor.AdminMember:
                    request.AsUser(AdminMemberUser);
                    break;
                case Actor.Owner:
                    request.AsUser(OwnerUser);
                    break;
                case Actor.ServerAdmin:
                    request.AsUser(ServerAdminUser, isAdmin: true);
                    break;
                case Actor.Deactivated:
                    request.AsUser(DeactivatedUser);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(actor));
            }

            using var response = await _client.SendAsync(request);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }
    }

    private Task<(int Status, string Body)> SendAsync(HttpRequestMessage request, string user, bool isAdmin = false)
    {
        request.AsUser(user, isAdmin);
        return SendAsync(request, actor: null);
    }

    #endregion

    #region Every row, every caller

    // The level a caller has in the case's organization, null for no membership
    private static OrganizationPermissions? LevelOf(Actor actor) => actor switch
    {
        Actor.ReadOnly => OrganizationPermissions.ReadOnly,
        Actor.ReadWrite => OrganizationPermissions.ReadWrite,
        Actor.ReadWriteDelete => OrganizationPermissions.ReadWriteDelete,
        Actor.AdminMember => OrganizationPermissions.Admin,
        _ => null
    };

    // What the matrix and the rules that are not levels say, from the table of the matrix
    private static bool Allowed(PermissionAction action, Actor actor)
    {
        var lowest = PermissionMatrixTable.LowestLevel[action.Id];
        if (WritesToADestination.Contains(action.Id) && lowest < OrganizationPermissions.ReadWrite)
            lowest = OrganizationPermissions.ReadWrite;

        return actor switch
        {
            Actor.Deactivated => false,
            Actor.ServerAdmin or Actor.Owner => true,
            // Anyone who is not a member reads a public dataset, and does nothing else
            Actor.Visitor or Actor.Outsider => action.Id == "dataset.read",
            _ => LevelOf(actor)!.Value >= lowest
        };
    }

    public static IEnumerable<TestCaseData> EveryRowAndCaller() =>
        from row in Rows
        from actor in Enum.GetValues<Actor>()
        select new TestCaseData(row.Action.Id, actor).SetName($"{row.Action.Id}_{actor}");

    [TestCaseSource(nameof(EveryRowAndCaller))]
    public async Task Route_AnswersEachCallerAsTheMatrixSays(string actionId, Actor actor)
    {
        var row = Rows.Single(r => r.Action.Id == actionId);
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(row.Request(world), actor);

        var because = $"{row.Route} as {actor}: {body}";
        if (Allowed(row.Action, actor))
        {
            status.ShouldBeInRange(200, 299, because);
            return;
        }

        status.ShouldBe(actor == Actor.Visitor ? 401 : 403, because);
        var problem = JsonNode.Parse(body)!.AsObject();
        problem.ContainsKey("sessionEnded").ShouldBe(actor == Actor.Deactivated, because);
    }

    [Test]
    public void EveryRowOfTheMatrix_HasARoute_AndALowestLevel()
    {
        Rows.Select(r => r.Action).ShouldBe(PermissionMatrix.All, ignoreOrder: true);
        PermissionMatrixTable.LowestLevel.Keys.ShouldBe(PermissionMatrix.All.Select(a => a.Id), ignoreOrder: true);
        foreach (var action in PermissionMatrix.All)
            action.Capability.MinimumLevel().ShouldBe(PermissionMatrixTable.LowestLevel[action.Id], action.Id);
    }

    #endregion

    #region Deleting entries

    [Test]
    public async Task Delete_OfAFileAndOfAFolder_AsReadWrite_Is403_AndBothStay()
    {
        var world = await NewWorldAsync();

        var (file, _) = await SendAsync(Form(HttpMethod.Delete, Ds(world) + "/obj", ("path", "a.txt")), ReadWriteUser);
        var (folder, _) = await SendAsync(Form(HttpMethod.Delete, Ds(world) + "/obj", ("path", "dir")), ReadWriteUser);

        file.ShouldBe(403);
        folder.ShouldBe(403);
        Indexed(world.DsFolder, "a.txt").ShouldBeTrue();
        Indexed(world.DsFolder, "dir").ShouldBeTrue();
        OnDisk(world.DsFolder, "a.txt").ShouldBeTrue();
        OnDisk(world.DsFolder, "dir/inner.txt").ShouldBeTrue();
    }

    [Test]
    public async Task Delete_OfAFileAndOfAFolder_AsReadWriteDelete_Is204_AndBothGo()
    {
        var world = await NewWorldAsync();

        var (file, _) = await SendAsync(Form(HttpMethod.Delete, Ds(world) + "/obj", ("path", "a.txt")), ReadWriteDeleteUser);
        var (folder, _) = await SendAsync(Form(HttpMethod.Delete, Ds(world) + "/obj", ("path", "dir")), ReadWriteDeleteUser);

        file.ShouldBe(204);
        folder.ShouldBe(204);
        Indexed(world.DsFolder, "a.txt").ShouldBeFalse();
        Indexed(world.DsFolder, "dir").ShouldBeFalse();
    }

    [TestCase(ReadWriteUser, 403, false)]
    [TestCase(ReadWriteDeleteUser, 200, true)]
    public async Task DeleteBatch_NeedsTheRightToDelete_ForEveryPath(string user, int expected, bool gone)
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(
            Form(HttpMethod.Delete, Ds(world) + "/obj/batch", ("paths", "a.txt"), ("paths", "dir")), user);

        status.ShouldBe(expected, body);
        Indexed(world.DsFolder, "a.txt").ShouldBe(!gone);
        Indexed(world.DsFolder, "dir").ShouldBe(!gone);
    }

    [Test]
    public async Task ARefusedDelete_IsLogged_WithTheUser_TheOrganization_TheDataset_AndTheAccessItNeeds()
    {
        var world = await NewWorldAsync();

        await SendAsync(Form(HttpMethod.Delete, Ds(world) + "/obj", ("path", "a.txt")), ReadWriteUser);

        var line = _logs.Records.SingleOrDefault(r => r.Message.StartsWith("Refused \"entry.delete\"", StringComparison.Ordinal));
        line.ShouldNotBeNull();
        line.Level.ShouldBe(LogLevel.Information);
        line.Message.ShouldContain(ReadWriteUser);
        line.Message.ShouldContain(world.Org);
        line.Message.ShouldContain(world.Ds);
        line.Message.ShouldContain("Delete");
    }

    /// <summary>
    /// The read routes of a dataset ask the dataset.read row of the matrix, not a capability of their own: a refused read
    /// is logged with the row, as the refusal of any guarded action is.
    /// </summary>
    [TestCase("")]
    [TestCase("/list")]
    [TestCase("/meta/list")]
    [TestCase("/tasks")]
    [TestCase("/builds/pending")]
    [TestCase("/stac")]
    public async Task ARefusedReadOfADataset_IsARefusalOfTheDatasetReadRow(string suffix)
    {
        var world = await NewWorldAsync();
        // The dataset is private: only the members read it
        lock (_gate)
            _publicRefs.RemoveWhere(world.DsFolder.Contains);

        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + suffix), OutsiderUser);

        status.ShouldBe(403, body);
        _logs.Records.ShouldContain(r => r.Level == LogLevel.Information &&
                                         r.Message.StartsWith("Refused \"dataset.read\"", StringComparison.Ordinal) &&
                                         r.Message.Contains(OutsiderUser) && r.Message.Contains(world.Ds) &&
                                         r.Message.Contains("Read"));
    }

    #endregion

    /// <summary>
    /// A refusal names the action the user lacks the right for, from its row of the matrix, not the capability the row
    /// needs: a refused move or rename said "not allowed to write to this dataset", a refused move to another dataset
    /// and a refused delete of a file "not allowed to delete this dataset". The status is the matrix's.
    /// </summary>
    [TestCase("PUT obj", ReadOnlyUser,
        "The current user is not allowed to move or rename files in this dataset")]
    [TestCase("POST transfer keepSource=false", ReadWriteUser,
        "The current user is not allowed to move files out of this dataset: moving files to another dataset needs the right to delete files in this one")]
    [TestCase("DELETE obj", ReadWriteUser, "The current user is not allowed to delete files in this dataset")]
    [TestCase("DELETE dataset", ReadWriteUser, "The current user is not allowed to delete this dataset")]
    [TestCase("POST obj (file)", ReadOnlyUser, "The current user is not allowed to add files to this dataset")]
    public async Task ARefusal_NamesTheActionOfItsRow(string route, string user, string detail)
    {
        var world = await NewWorldAsync();
        var row = Rows.Single(r => r.Route == route);

        var (status, body) = await SendAsync(row.Request(world), user);

        status.ShouldBe(403, body);
        JsonNode.Parse(body)!["detail"]!.GetValue<string>().ShouldBe(detail);
        Indexed(world.DsFolder, "a.txt").ShouldBeTrue();
    }

    #region Reading the tasks of a dataset

    private const string TaskReadRefusal =
        "The current user is not allowed to read the tasks of the datasets of this organization: only its members can";

    // A task of the case's dataset: of a user (null: of no user) and of a tool
    private async Task<string> AddTaskAsync(World world, string? userName, string toolId)
    {
        var jobId = $"pmx-task-{Guid.NewGuid():N}";
        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        context.JobIndices.Add(new JobIndex
        {
            JobId = jobId, OrgSlug = world.Org, DsSlug = world.Ds, ToolId = toolId, ToolVersion = "1",
            UserId = userName is null ? null : _ids[userName], CurrentState = "Succeeded",
            CreatedAtUtc = DateTime.UtcNow, LastStateChangeUtc = DateTime.UtcNow
        });
        await context.SaveChangesAsync();
        return jobId;
    }

    /// <summary>
    /// The tasks of a public dataset name the users who started and cancelled them: their list, the stream of their
    /// changes, a task and its log are for the members of the organization. A visitor is refused with 401 ("Not signed
    /// in") and a signed-in user who is not a member with 403, with the text of the row; the dataset itself stays
    /// readable.
    /// </summary>
    [TestCase("/tasks")]
    [TestCase("/tasks/events")]
    [TestCase("/tasks/{system}")]
    [TestCase("/tasks/{system}/log")]
    [TestCase("/tasks/{owner}")]
    public async Task TheTasksOfAPublicDataset_AreRefusedToWhoIsNotAMember(string suffix)
    {
        var world = await NewWorldAsync();
        var path = Ds(world) + suffix
            .Replace("{system}", await AddTaskAsync(world, null, "build"), StringComparison.Ordinal)
            .Replace("{owner}", await AddTaskAsync(world, OwnerUser, "raster-export"), StringComparison.Ordinal);

        foreach (var (actor, expected) in new[] { (Actor.Visitor, 401), (Actor.Outsider, 403) })
        {
            var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, path), actor);

            status.ShouldBe(expected, $"{suffix} as {actor}: {body}");
            // A visitor gets the 401 of every request that needs a user; the outsider the text of the row
            JsonNode.Parse(body)!["detail"]!.GetValue<string>()
                .ShouldBe(actor == Actor.Visitor ? "Not signed in" : TaskReadRefusal);
        }

        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world)), Actor.Visitor)).Status.ShouldBe(200);
        _logs.Records.ShouldContain(r => r.Level == LogLevel.Information &&
                                         r.Message.StartsWith("Refused \"task.read\"", StringComparison.Ordinal) &&
                                         r.Message.Contains(OutsiderUser));
    }

    [TestCase(Actor.ReadOnly)]
    [TestCase(Actor.Owner)]
    [TestCase(Actor.ServerAdmin)]
    public async Task AMember_ReadsTheTasks_AndATaskOfNoUser(Actor actor)
    {
        var world = await NewWorldAsync();
        var system = await AddTaskAsync(world, null, "build");

        var (list, listBody) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks"), actor);
        var (task, taskBody) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks/" + system), actor);
        var (log, logBody) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + $"/tasks/{system}/log"), actor);

        list.ShouldBe(200, listBody);
        listBody.ShouldContain(system);
        task.ShouldBe(200, taskBody);
        log.ShouldBe(200, logBody);
    }

    // The Hub decides a row with the organization's permissions of GET /orgs/{org} and the row of the generated module:
    // the boolean of its capability, and isMember for a row that is for the members only. A user who only reads a
    // public organization (canRead) is no member, so task.read evaluates false for them, as the server refuses it, and
    // true for a Read Only member, whom the server lets in
    [TestCase(Actor.Outsider, false)]
    [TestCase(Actor.ReadOnly, true)]
    [TestCase(Actor.Owner, true)]
    public async Task TheOrganizationsPermissions_EvaluateTaskRead_AsTheServerDecidesIt(Actor actor, bool expected)
    {
        var world = await NewWorldAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            (await context.Organizations.SingleAsync(o => o.Slug == world.Org)).IsPublic = true;
            await context.SaveChangesAsync();
        }

        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/orgs/{world.Org}"), actor);
        status.ShouldBe(200, body);
        var permissions = JsonNode.Parse(body)!["permissions"]!.AsObject();
        var row = PermissionMatrix.TaskRead;
        var capability = permissions["can" + row.Capability]!.GetValue<bool>();
        var evaluated = capability && (!row.MembersOnly || permissions["isMember"]!.GetValue<bool>());

        permissions["canRead"]!.GetValue<bool>().ShouldBeTrue("the public organization stays readable");
        evaluated.ShouldBe(expected);
        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks"), actor)).Status
            .ShouldBe(expected ? 200 : 403);
    }

    // The caller who started a task of a read tool (an export of a public dataset) follows it without being a member:
    // a signed-in user its own task, a visitor a task of no user of a read tool, as an anonymous export is
    [Test]
    public async Task WhoStartedATask_ReadsIt_WithoutBeingAMember()
    {
        var world = await NewWorldAsync();
        var own = await AddTaskAsync(world, OutsiderUser, "raster-export");
        var anonymous = await AddTaskAsync(world, null, "raster-export");

        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks/" + own), Actor.Outsider))
            .Status.ShouldBe(200);
        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + $"/tasks/{own}/log"), Actor.Outsider))
            .Status.ShouldBe(200);
        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks/" + anonymous), Actor.Visitor))
            .Status.ShouldBe(200);

        // Not the task of somebody else, nor the anonymous one for a signed-in user
        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks/" + own), Actor.Visitor))
            .Status.ShouldBe(401);
        (await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/tasks/" + anonymous), Actor.Outsider))
            .Status.ShouldBe(403);
    }

    #endregion

    #region Transfers

    [Test]
    public async Task Transfer_ThatRemovesTheSource_AsReadWrite_Is403_AndChangesNothing()
    {
        var world = await NewWorldAsync();

        var (status, _) = await SendAsync(Transfer(world, keepSource: false), ReadWriteUser);

        status.ShouldBe(403);
        Indexed(world.DsFolder, "a.txt").ShouldBeTrue();
        Indexed(world.OtherFolder, "a.txt").ShouldBeFalse();
        OnDisk(world.DsFolder, "a.txt").ShouldBeTrue();
        OnDisk(world.OtherFolder, "a.txt").ShouldBeFalse();
    }

    [Test]
    public async Task Transfer_ThatKeepsTheSource_AsReadWrite_Succeeds_AndLeavesTheSource()
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(Transfer(world, keepSource: true), ReadWriteUser);

        status.ShouldBe(204, body);
        Indexed(world.DsFolder, "a.txt").ShouldBeTrue();
        Indexed(world.OtherFolder, "a.txt").ShouldBeTrue();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Transfer_AsReadWriteDelete_Succeeds_WithAndWithoutTheSource(bool keepSource)
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(Transfer(world, keepSource), ReadWriteDeleteUser);

        status.ShouldBe(204, body);
        Indexed(world.OtherFolder, "a.txt").ShouldBeTrue();
        Indexed(world.DsFolder, "a.txt").ShouldBe(keepSource);
    }

    #endregion

    #region Organizations

    [TestCase(ReadWriteUser)]
    [TestCase(ReadWriteDeleteUser)]
    public async Task EditOrganization_AsAMemberBelowAdmin_Is403_AndChangesNoField(string user)
    {
        var world = await NewWorldAsync();
        var before = await LoadOrganizationAsync(world.Org);

        var (status, _) = await SendAsync(
            Form(HttpMethod.Put, $"/orgs/{world.Org}", ("name", "Taken over"), ("description", "changed"), ("isPublic", "true")),
            user);

        status.ShouldBe(403);
        var after = await LoadOrganizationAsync(world.Org);
        after.Name.ShouldBe(before.Name);
        after.Description.ShouldBe(before.Description);
        after.IsPublic.ShouldBe(before.IsPublic);
        after.OwnerId.ShouldBe(before.OwnerId);
        _logs.Records.ShouldContain(r => r.Level == LogLevel.Information &&
                                         r.Message.StartsWith("Refused \"organization.edit\"", StringComparison.Ordinal) &&
                                         r.Message.Contains(user) && r.Message.Contains(world.Org) &&
                                         r.Message.Contains("Admin"));
    }

    /// <summary>
    /// The management of the members and the logo of an organization ask the organization.manageMembers row of the
    /// access resolver: a refusal is logged with the row, the user and the organization, and answers the one message of
    /// the administrator rule.
    /// </summary>
    [TestCase("POST member")]
    [TestCase("GET members")]
    [TestCase("DELETE logo")]
    public async Task ARefusedManagementOfAnOrganization_IsARefusalOfItsRow_Logged(string route)
    {
        var world = await NewWorldAsync();
        var request = route switch
        {
            "POST member" => new HttpRequestMessage(HttpMethod.Post, $"/orgs/{world.Org}/members")
            {
                Content = JsonContent.Create(new { userName = NewMemberUser, permissions = 0 })
            },
            "GET members" => new HttpRequestMessage(HttpMethod.Get, $"/orgs/{world.Org}/members"),
            _ => new HttpRequestMessage(HttpMethod.Delete, $"/orgs/{world.Org}/logo")
        };

        var (status, body) = await SendAsync(request, ReadWriteDeleteUser);

        status.ShouldBe(403, body);
        JsonNode.Parse(body)!["detail"]!.GetValue<string>().ShouldBe(AccessDeniedMessages.OrganizationAdminRequired);
        _logs.Records.ShouldContain(r => r.Level == LogLevel.Information &&
                                         r.Message.StartsWith("Refused \"organization.manageMembers\"",
                                             StringComparison.Ordinal) &&
                                         r.Message.Contains(ReadWriteDeleteUser) && r.Message.Contains(world.Org) &&
                                         r.Message.Contains("Admin"));
    }

    /// <summary>
    /// The member list (user names, e-mails and levels) is what the row organization.manageMembers says, "See and
    /// manage the members": a server administrator, the owner and an Admin member read it; a member of a lower level
    /// and an outsider are refused with the refusal of the row.
    /// </summary>
    [TestCase(Actor.ReadOnly, false)]
    [TestCase(Actor.ReadWrite, false)]
    [TestCase(Actor.ReadWriteDelete, false)]
    [TestCase(Actor.Outsider, false)]
    [TestCase(Actor.AdminMember, true)]
    [TestCase(Actor.Owner, true)]
    [TestCase(Actor.ServerAdmin, true)]
    public async Task TheMemberList_IsForThoseWhoManageTheMembers(Actor actor, bool allowed)
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, $"/orgs/{world.Org}/members"), actor);

        if (allowed)
        {
            status.ShouldBe(200, body);
            JsonNode.Parse(body)!.AsArray().Select(m => m!["userName"]!.GetValue<string>())
                .ShouldContain(ReadOnlyUser);
            return;
        }

        status.ShouldBe(403, body);
        JsonNode.Parse(body)!["detail"]!.GetValue<string>().ShouldBe(AccessDeniedMessages.OrganizationAdminRequired);
        body.ShouldNotContain(ReadOnlyUser);
    }

    [Test]
    public async Task EditOrganization_AsAnAdminMember_Is204_AndChangesTheFields()
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(
            Form(HttpMethod.Put, $"/orgs/{world.Org}", ("name", "Renamed"), ("description", "changed"), ("isPublic", "false")),
            AdminMemberUser);

        status.ShouldBe(204, body);
        var after = await LoadOrganizationAsync(world.Org);
        after.Name.ShouldBe("Renamed");
        after.Description.ShouldBe("changed");
        after.OwnerId.ShouldBe(_ids[OwnerUser]);
    }

    [Test]
    public async Task DeleteOrganization_AsReadWriteDelete_Is403_AndTheOrganizationAndItsDatasetsStay()
    {
        var world = await NewWorldAsync();

        var (status, _) = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/orgs/{world.Org}"), ReadWriteDeleteUser);

        status.ShouldBe(403);
        (await OrganizationExistsAsync(world.Org)).ShouldBeTrue();
        (await DatasetCountAsync(world.Org)).ShouldBe(2);
        _logs.Records.ShouldContain(r => r.Level == LogLevel.Information &&
                                         r.Message.StartsWith("Refused \"organization.delete\"", StringComparison.Ordinal) &&
                                         r.Message.Contains(ReadWriteDeleteUser) && r.Message.Contains(world.Org));
    }

    [Test]
    public async Task DeleteOrganization_AsAnAdminMember_Succeeds_AlsoForItsDatasets()
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/orgs/{world.Org}"), AdminMemberUser);

        status.ShouldBe(204, body);
        (await OrganizationExistsAsync(world.Org)).ShouldBeFalse();
        (await DatasetCountAsync(world.Org)).ShouldBe(0);
    }

    [Test]
    public async Task TheOwnerOfThePublicOrganization_IsNotAServerAdmin_AndDoesNotDeleteIt_ButEditsAndManagesIt()
    {
        // The public organization of the host, owned by someone who is not a server administrator
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            var organization = await context.Organizations.SingleOrDefaultAsync(o => o.Slug == MagicStrings.PublicOrganizationSlug);
            if (organization == null)
                organization = Seed.PublicOrganization(context);
            organization.OwnerId = _ids[PublicOwnerUser];
            await context.SaveChangesAsync();
        }

        var (edit, editBody) = await SendAsync(
            Form(HttpMethod.Put, $"/orgs/{MagicStrings.PublicOrganizationSlug}", ("name", "Public"), ("description", "edited"),
                ("isPublic", "true")), PublicOwnerUser);
        var (members, membersBody) = await SendAsync(
            new HttpRequestMessage(HttpMethod.Post, $"/orgs/{MagicStrings.PublicOrganizationSlug}/members")
            {
                Content = JsonContent.Create(new { userName = NewMemberUser, permissions = 0 })
            }, PublicOwnerUser);
        var (delete, _) = await SendAsync(
            new HttpRequestMessage(HttpMethod.Delete, $"/orgs/{MagicStrings.PublicOrganizationSlug}"), PublicOwnerUser);

        edit.ShouldBe(204, editBody);
        members.ShouldBe(204, membersBody);
        delete.ShouldBe(403);
        (await OrganizationExistsAsync(MagicStrings.PublicOrganizationSlug)).ShouldBeTrue();
    }

    #endregion

    #region The permissions of the organization list

    private async Task<JsonObject> PermissionsOfAsync(string org, string user)
    {
        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/orgs"), user);
        status.ShouldBe(200, body);
        return JsonNode.Parse(body)!.AsArray()
            .Single(o => o!["slug"]!.GetValue<string>() == org)!["permissions"]!.AsObject();
    }

    [TestCase(ReadOnlyUser, true, false, false, false, false)]
    [TestCase(ReadWriteUser, true, true, false, false, false)]
    [TestCase(ReadWriteDeleteUser, true, true, true, false, false)]
    [TestCase(AdminMemberUser, true, true, true, true, true)]
    [TestCase(OwnerUser, true, true, true, true, true)]
    [TestCase(ServerAdminUser, true, true, true, true, true)]
    public async Task OrganizationList_CarriesOneBooleanForEachCapability(string user, bool canRead, bool canWrite,
        bool canDelete, bool canAdmin, bool canManageMembers)
    {
        var world = await NewWorldAsync();

        var permissions = await PermissionsOfAsync(world.Org, user);

        permissions["canRead"]!.GetValue<bool>().ShouldBe(canRead);
        permissions["canWrite"]!.GetValue<bool>().ShouldBe(canWrite);
        permissions["canDelete"]!.GetValue<bool>().ShouldBe(canDelete);
        permissions["canAdmin"]!.GetValue<bool>().ShouldBe(canAdmin);
        permissions["canManageMembers"]!.GetValue<bool>().ShouldBe(canManageMembers);
    }

    /// <summary>
    /// The default <c>public</c> organization of the host has no owner: only a server administrator reads it (and a
    /// member of it, if it had one). The lists agree with that rule, as they do for any organization a caller cannot
    /// read: it is not listed to a signed-in user who is not a server administrator (GET /orgs), nor in the list of the
    /// organizations that anyone reads (GET /orgs/public), and its datasets stay refused to that user.
    /// </summary>
    [Test]
    public async Task ThePublicOrganizationWithoutAnOwner_IsListedOnlyToThoseWhoReadIt()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
            var organization = await context.Organizations.SingleOrDefaultAsync(o => o.Slug == MagicStrings.PublicOrganizationSlug)
                               ?? Seed.PublicOrganization(context);
            organization.OwnerId = null;
            organization.IsPublic = true;
            await context.SaveChangesAsync();
        }

        static bool Lists(string body) => JsonNode.Parse(body)!.AsArray()
            .Any(o => o!["slug"]!.GetValue<string>() == MagicStrings.PublicOrganizationSlug);

        var (userList, userListBody) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/orgs"), Actor.Outsider);
        var (publicList, publicListBody) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/orgs/public"), Actor.Outsider);
        var (datasets, _) = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"/orgs/{MagicStrings.PublicOrganizationSlug}/ds"), Actor.Outsider);
        var (adminList, adminListBody) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/orgs"), Actor.ServerAdmin);
        var (adminDatasets, _) = await SendAsync(
            new HttpRequestMessage(HttpMethod.Get, $"/orgs/{MagicStrings.PublicOrganizationSlug}/ds"), Actor.ServerAdmin);

        userList.ShouldBe(200, userListBody);
        Lists(userListBody).ShouldBeFalse(userListBody);
        publicList.ShouldBe(200, publicListBody);
        Lists(publicListBody).ShouldBeFalse(publicListBody);
        datasets.ShouldBe(403);
        adminList.ShouldBe(200, adminListBody);
        Lists(adminListBody).ShouldBeTrue(adminListBody);
        adminDatasets.ShouldBe(200);
    }

    #endregion

    #region A deactivated account

    [Test]
    public async Task ADeactivatedAccount_IsRefusedWith403_ThatSaysOnlyTheSessionHasEnded()
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, Ds(world) + "/list"), DeactivatedUser);

        status.ShouldBe(403);
        var problem = JsonNode.Parse(body)!.AsObject();
        problem["sessionEnded"]!.GetValue<bool>().ShouldBeTrue();
        problem["detail"]!.GetValue<string>().ShouldBe("The session has ended");
        problem["status"]!.GetValue<int>().ShouldBe(403);
        problem["noRetry"]!.GetValue<bool>().ShouldBeTrue();
        // Nothing of the account, the dataset or the organization
        body.ShouldNotContain(world.Org);
        body.ShouldNotContain(world.Ds);
        body.ShouldNotContain(DeactivatedUser);
        body.ToLowerInvariant().ShouldNotContain("deactivated");
        body.ToLowerInvariant().ShouldNotContain("disabled");
    }

    [TestCase("GET", "/ds/{ds}")]
    [TestCase("GET", "/ds/{ds}/list")]
    [TestCase("GET", "/ds/{ds}/meta/list")]
    [TestCase("GET", "/ds/{ds}/tasks")]
    [TestCase("GET", "/ds/{ds}/builds/pending")]
    [TestCase("POST", "/ds/{ds}/tasks/clear")]
    [TestCase("GET", "/ds/{ds}/stac")]
    [TestCase("GET", "")]
    [TestCase("GET", "/members")]
    [TestCase("GET", "/report-settings")]
    public async Task ADeactivatedAccount_IsEndedOnEveryRouteThatRefusesIt(string method, string suffix)
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(
            new HttpRequestMessage(new HttpMethod(method), $"/orgs/{world.Org}" + suffix.Replace("{ds}", world.Ds)),
            DeactivatedUser);

        status.ShouldBe(403, body);
        JsonNode.Parse(body)!["sessionEnded"]!.GetValue<bool>().ShouldBeTrue(body);
    }

    [Test]
    public async Task ADeactivatedServerAdministrator_IsEndedOnAnAdminRoute()
    {
        var (status, body) = await SendAsync(new HttpRequestMessage(HttpMethod.Get, "/users"), DeactivatedUser, isAdmin: true);

        status.ShouldBe(403, body);
        JsonNode.Parse(body)!["sessionEnded"]!.GetValue<bool>().ShouldBeTrue(body);
    }

    [Test]
    public async Task APlainRefusal_HasNoSessionEndedMember()
    {
        var world = await NewWorldAsync();

        var (status, body) = await SendAsync(
            Form(HttpMethod.Delete, Ds(world) + "/obj", ("path", "a.txt")), ReadWriteUser);

        status.ShouldBe(403);
        JsonNode.Parse(body)!.AsObject().ContainsKey("sessionEnded").ShouldBeFalse(body);
    }

    #endregion
}
