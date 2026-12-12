using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using Serilog.Core;
using Registry.Common;
using Registry.Ports.DroneDB;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Test.Support;

namespace Registry.Web.Test.ProcessingNodes;

/// <summary>
/// A running Registry host (<see cref="RegistryWebFactory"/>) with a node client that answers what a test says and a clock a
/// test moves, the users of an organization (owner, administrator, writer, reader, outsider, administrator of the instance),
/// and what the HTTP tests of the processing nodes need to send a request and to read the database and the log. The node
/// client is the only thing that is not the real host: no request leaves the process.
/// </summary>
internal sealed class NodeWorld : IDisposable
{
    public const string Owner = "nw-owner";
    public const string OrgAdmin = "nw-orgadmin";
    public const string Writer = "nw-writer";
    public const string Reader = "nw-reader";
    public const string Outsider = "nw-outsider";
    public const string InstanceAdmin = "nw-instadmin";

    /// <summary>The body of a node that answers <c>/info</c> as a NodeODX node.</summary>
    public const string InfoBody = """{"version":"2.4.0","taskQueueCount":0,"engine":"odx"}""";

    private readonly ConcurrentDictionary<string, Func<NodeOdxEndpoint, Task<NodeOdxRawResponse>>> _answers = new();
    private readonly ConcurrentQueue<NodeOdxEndpoint> _probed = new();
    private readonly Dictionary<string, string> _ids = new();
    private readonly ConcurrentDictionary<string, byte> _publicRefs = new();
    private int _orgCounter;
    private int _hostCounter;

    private NodeWorld()
    {
        Node = new Mock<INodeOdxClient>();
        Node.Setup(n => n.ProbeInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns<NodeOdxEndpoint, CancellationToken>((endpoint, _) =>
            {
                _probed.Enqueue(endpoint);
                var host = new Uri(endpoint.Url).Host;
                return _answers.TryGetValue(host, out var answer) ? answer(endpoint) : Task.FromResult(Verified);
            });
    }

    public RegistryWebFactory Factory { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    /// <summary>The node client the host uses.</summary>
    public Mock<INodeOdxClient> Node { get; }

    /// <summary>The clock of the probe limit.</summary>
    public ManualTimeProvider Time { get; } = new();

    /// <summary>What the host logged.</summary>
    public LogCapture Logs { get; } = new();

    /// <summary>The probes the host made, in order.</summary>
    public IReadOnlyList<NodeOdxEndpoint> Probed => [.. _probed];

    /// <summary>The last probe the host made.</summary>
    public NodeOdxEndpoint LastProbe => _probed.Last();

    public static NodeOdxRawResponse Verified => new(200, InfoBody);

    public static NodeOdxRawResponse Raw(int status, string body = "") => new(status, body);

    /// <summary>
    /// Boots the host with the given configuration keys, and its users; <paramref name="services"/> changes the services of
    /// the host after the world's own.
    /// </summary>
    public static async Task<NodeWorld> StartAsync(IDictionary<string, string>? settings = null,
        Action<IServiceCollection>? services = null)
    {
        var world = new NodeWorld();
        var all = new Dictionary<string, string>
        {
            ["AppSettings:ProcessingPlatform:NodeOdx:0:Id"] = "cfg",
            ["AppSettings:ProcessingPlatform:NodeOdx:0:Url"] = "http://config-node.local:3000",
            ["AppSettings:ProcessingPlatform:NodeOdx:0:Title"] = "Config node",
            ["Serilog:LevelSwitches:$controlSwitch"] = "Information",
            // A Debug build logs the parameter values of every SQL command (EF sensitive-data logging), the URL of a
            // node among them: the tests read what Registry logs, the same in Debug and in Release
            ["Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore.Database.Command"] = "Warning"
        };
        if (settings != null)
            foreach (var (key, value) in settings)
                all[key] = value;

        world.Factory = new RegistryWebFactory(all, collection =>
        {
            collection.RemoveAll<INodeOdxClient>();
            collection.AddSingleton(world.Node.Object);

            // The probe limit runs on the clock of the test
            collection.RemoveAll<NodeProbeLimiter>();
            collection.AddSingleton(sp => new NodeProbeLimiter(sp.GetRequiredService<IOptions<ProcessingPlatformSettings>>(), world.Time));

            collection.AddSingleton<ILogEventSink>(world.Logs);
            services?.Invoke(collection);
        });
        // A dataset is private unless its reference is one of the public ones (native ddb throws on a missing key)
        world.Factory.DdbWrapper.Setup(d => d.MetaGet(It.IsAny<string>(), "visibility", It.IsAny<string?>()))
            .Returns((string path, string _, string? _) => world._publicRefs.Keys.Any(path.Contains)
                ? $$"""{"data":{{(int)Visibility.Public}},"id":"visibility","mtime":0}"""
                : throw new DdbException("Key not found"));
        world.Client = world.Factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        foreach (var name in new[] { Owner, OrgAdmin, Writer, Reader, Outsider })
            world._ids[name] = (await world.Factory.CreateUserAsync(name)).Id;
        world._ids[InstanceAdmin] = (await world.Factory.CreateUserAsync(InstanceAdmin, isAdmin: true)).Id;
        return world;
    }

    public void Dispose()
    {
        Client?.Dispose();
        Factory?.Dispose();
    }

    /// <summary>The id of one of the users.</summary>
    public string IdOf(string user) => _ids[user];

    /// <summary>A host name no other call of this world used: each test can probe it without meeting the limit of another.</summary>
    public string NewHost() => $"node-{Interlocked.Increment(ref _hostCounter)}.example";

    /// <summary>What the node at <paramref name="host"/> answers to the probe (a test's own host, from <see cref="NewHost"/>).</summary>
    public void Answer(string host, Func<NodeOdxEndpoint, NodeOdxRawResponse> answer) =>
        _answers[host] = endpoint => Task.FromResult(answer(endpoint));

    /// <summary>
    /// Holds the probes of the given hosts until each of them is probed, then lets them all answer as a node: the requests
    /// that probe them have all passed what they check before their probe when any of them goes on.
    /// </summary>
    public void HoldUntilAllProbed(params string[] hosts)
    {
        var allProbed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probed = 0;
        foreach (var host in hosts)
            _answers[host] = async _ =>
            {
                if (Interlocked.Increment(ref probed) == hosts.Length)
                    allProbed.SetResult();
                await allProbed.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return Verified;
            };
    }

    /// <summary>What the node at <paramref name="host"/> does to the probe, when it fails instead of answering.</summary>
    public void Fail(string host, Exception failure) =>
        _answers[host] = _ => Task.FromException<NodeOdxRawResponse>(failure);

    /// <summary>The node at <paramref name="host"/> answers as a node only to a token (an empty 401 without one, as Lightning does).</summary>
    public void NeedsToken(string host) =>
        Answer(host, endpoint => string.IsNullOrEmpty(endpoint.Token) ? Raw(401) : Verified);

    /// <summary>An organization of its own (an owner, an administrator, a writer and a reader), without datasets.</summary>
    public async Task<string> NewOrganizationAsync()
    {
        var slug = $"nw-org-{Interlocked.Increment(ref _orgCounter)}";
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var org = Seed.Organization(context, slug, ownerId: _ids[Owner]);
        foreach (var (user, permission) in new[]
                 {
                     (OrgAdmin, OrganizationPermissions.Admin), (Writer, OrganizationPermissions.ReadWrite),
                     (Reader, OrganizationPermissions.ReadOnly)
                 })
            context.OrganizationsUsers.Add(new OrganizationUser
            {
                Organization = org, OrganizationSlug = slug, UserId = _ids[user], Permissions = permission,
                GrantedAt = DateTime.UtcNow, GrantedBy = _ids[Owner]
            });
        await context.SaveChangesAsync();
        return slug;
    }

    /// <summary>Changes the permission a user has in an organization (every organization of this world gives each user a fixed one).</summary>
    public async Task SetPermissionAsync(string org, string user, OrganizationPermissions permission)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var membership = await context.OrganizationsUsers.SingleAsync(u => u.OrganizationSlug == org && u.UserId == _ids[user]);
        membership.Permissions = permission;
        await context.SaveChangesAsync();
    }

    /// <summary>A dataset of the organization, private unless <paramref name="isPublic"/>.</summary>
    public async Task<string> NewDatasetAsync(string org, string slug, bool isPublic = false)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var organization = await context.Organizations.SingleAsync(o => o.Slug == org);
        var dataset = Seed.Dataset(context, organization, slug);
        await context.SaveChangesAsync();
        if (isPublic)
            _publicRefs[dataset.InternalRef.ToString()] = 0;
        return slug;
    }

    /// <summary>A task of a dataset, as the index holds it when the task ran on a node.</summary>
    public async Task SeedTaskAsync(string org, string dataset, string jobId, string? nodeId, string? source, string? label,
        string? host, string state = "Succeeded", string? userId = null)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        context.JobIndices.Add(new JobIndex
        {
            JobId = jobId, OrgSlug = org, DsSlug = dataset, ToolId = "photogrammetry", ToolVersion = "2",
            CurrentState = state, CreatedAtUtc = DateTime.UtcNow, LastStateChangeUtc = DateTime.UtcNow, UserId = userId,
            NodeId = nodeId, NodeSource = source, NodeLabel = label, NodeHost = host
        });
        await context.SaveChangesAsync();
    }

    /// <summary>The answer of the host to a request.</summary>
    public sealed record Reply(int Status, HttpResponseMessage Response, string Text)
    {
        public JsonNode Json => JsonNode.Parse(Text)!;

        public string? Header(string name) =>
            Response.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

        public string? Error(string field) => Json["errors"]?[field]?[0]?.GetValue<string>();
    }

    /// <summary>Sends a request as <paramref name="user"/> (null: anonymous), with a JSON body when there is one.</summary>
    public async Task<Reply> SendAsync(HttpMethod method, string url, string? user, string? json = null)
    {
        using var request = new HttpRequestMessage(method, url);
        if (json != null)
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (user != null)
            request.AsUser(user, isAdmin: user == InstanceAdmin);
        var response = await Client.SendAsync(request);
        return new Reply((int)response.StatusCode, response, await response.Content.ReadAsStringAsync());
    }

    public Task<Reply> GetAsync(string url, string? user) => SendAsync(HttpMethod.Get, url, user);

    /// <summary>The node rows of an organization, as the database holds them.</summary>
    public async Task<List<OrganizationProcessingNode>> RowsAsync(string org)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        return await context.OrganizationProcessingNodes.AsNoTracking().Where(n => n.OrgSlug == org)
            .OrderBy(n => n.CreatedAtUtc).ThenBy(n => n.NodeId).ToListAsync();
    }

    public async Task<OrganizationProcessingNode?> RowAsync(string org, string nodeId) =>
        (await RowsAsync(org)).SingleOrDefault(n => n.NodeId == nodeId);

    /// <summary>Stores a row directly (a state no request makes: a saved URL a setting no longer allows).</summary>
    public async Task<string> SeedNodeAsync(string org, string title, string url, string? verifyError = null,
        string? token = null, int version = 1, string? provider = null)
    {
        using var scope = Factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RegistryContext>();
        var protector = scope.ServiceProvider.GetRequiredService<INodeCredentialProtector>();
        var id = OrganizationNodeStore.NewId();
        context.OrganizationProcessingNodes.Add(new OrganizationProcessingNode
        {
            NodeId = id, OrgSlug = org, Title = title, TitleKey = OrganizationProcessingNode.TitleKeyOf(title), Url = url,
            ProtectedToken = token == null ? null : protector.Protect(token), Provider = provider,
            VerifiedAtUtc = verifyError == null ? DateTime.UtcNow : null, VerifyError = verifyError,
            CreatedBy = "seed", UpdatedBy = "seed", CreatedAtUtc = DateTime.UtcNow, UpdatedAtUtc = DateTime.UtcNow, Version = version
        });
        await context.SaveChangesAsync();
        return id;
    }

    public static string Route(string org, string? rest = null) => $"/orgs/{org}/processingNodes" + (rest == null ? "" : "/" + rest);

    /// <summary>Adds a node as an administrator of the organization, and moves the clock past the probe limit.</summary>
    public async Task<Reply> CreateAsync(string org, string title, string host, string? token = null, string? user = OrgAdmin,
        string scheme = "https")
    {
        var body = new JsonObject { ["title"] = title, ["url"] = $"{scheme}://{host}" };
        if (token != null)
            body["token"] = token;
        var reply = await SendAsync(HttpMethod.Post, Route(org), user, body.ToJsonString());
        Time.Advance(TimeSpan.FromSeconds(11));
        return reply;
    }
}
