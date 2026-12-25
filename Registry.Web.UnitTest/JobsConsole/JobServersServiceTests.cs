using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Data.Models;
using Registry.Web.Models.Configuration;
using Registry.Web.Models.DTO;
using Registry.Web.Services.Adapters;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.JobsConsole;
using Registry.Web.Services.Processing;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test.JobsConsole;

/// <summary><see cref="JobServersService"/>: the job hosts and the NodeODX nodes of the console.</summary>
[TestFixture]
public sealed class JobServersServiceTests
{
    [Test]
    public async Task TheNodes_AreProbedOnceForSeveralConsoles_WithTheTasksOfTheRegistryOnEach()
    {
        using var db = TestDb.Create<RegistryContext>();
        await using var context = db.NewContext();
        var id = 0;
        void Task_(string node, string source, bool waiting) => context.JobIndices.Add(new JobIndex
        {
            JobId = (++id).ToString(System.Globalization.CultureInfo.InvariantCulture), OrgSlug = "org", DsSlug = "ds",
            ToolId = "photogrammetry", ToolVersion = "1", CurrentState = "Processing", CreatedAtUtc = DateTime.UtcNow,
            NodeId = node, NodeSource = source, NodeLabel = source == "org" ? "Office node" : "Lab",
            WaitingForNode = waiting
        });
        Task_("lab", "config", true);
        Task_("lab", "config", false);
        Task_("lab", "config", false);
        Task_("abc", "org", true);
        var time = new FakeTime(DateTime.UtcNow);
        context.JobHostHeartbeats.AddRange(
            new JobHostHeartbeat
            {
                Machine = "busy", Role = "Default", Version = "3", Cores = 8, UpdatedAtUtc = time.Now,
                BudgetJson = JsonSerializer.Serialize(new ProcessingBudgetDto(2, 8, 4, 2, 1024, 512)),
                DisksJson = JsonSerializer.Serialize(new[] { new JobHostDiskDto("cache", 1, 2) })
            },
            new JobHostHeartbeat
            {
                Machine = "gone", Role = "ProcessingNode", Version = "3", DisksJson = "[]",
                UpdatedAtUtc = time.Now.AddMinutes(-6)
            });
        await context.SaveChangesAsync();
        var scopes = new TestScopes();
        scopes.Add(db.Options);

        var registry = new NodeOdxNodeRegistry(Microsoft.Extensions.Options.Options.Create(new ProcessingPlatformSettings
        {
            NodeOdx =
            [
                new NodeOdxNodeConfig { Id = "lab", Url = "http://lab", Title = "Lab" },
                new NodeOdxNodeConfig { Id = "shared", Url = "http://shared", RequiresUserToken = true }
            ]
        }));
        var probes = 0;
        var client = new Mock<INodeOdxClient>();
        client.Setup(c => c.GetInfoAsync(It.IsAny<NodeOdxEndpoint>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                probes++;
                return Task.FromException<NodeOdxInfo>(new TimeoutException("http://lab/info?token=secret is away"));
            });
        await using var services = new ServiceCollection()
            .AddSingleton(new ProcessingNodeCatalog(registry, client.Object, NullLogger<ProcessingNodeCatalog>.Instance))
            .BuildServiceProvider();
        var service = new JobServersService(
            HostResourceBudget.Create(InstanceType.WebServer, HostFacts.Current(), new HostResourceOptions(),
                new DdbRuntimeOptions(), _ => null),
            registry, new JobNodeProbes(services.GetRequiredService<IServiceScopeFactory>(), time),
            new JobIndexQuery(context), new JobHostHeartbeats(scopes, time),
            Microsoft.Extensions.Options.Options.Create(new JobsConsoleSettings()), time);

        await service.GetAsync();
        var answer = await service.GetAsync();
        var nodes = answer.Nodes;

        answer.Hosts.Select(h => (h.Machine, h.Lost, h.Cores, h.Budget?.HeavyWorkers, h.Disks.Count))
            .ShouldBe([("busy", false, 8, 2, 1), ("gone", true, 0, null, 0)]);
        answer.Hosts[0].UpdatedAt.Kind.ShouldBe(DateTimeKind.Utc);

        probes.ShouldBe(1);
        nodes.Select(n => (n.Id, n.Title, n.Source, n.Reachable, n.Waiting, n.Running)).ShouldBe(
        [
            ("lab", "Lab", "config", false, 1, 2),
            ("shared", "shared", "shared", null, 0, 0),
            ("abc", "Office node", "org", null, 1, 0)
        ]);
        nodes[0].Error.ShouldNotBeNull().ShouldNotContain("secret");
        time.Advance(TimeSpan.FromMinutes(1));
        await service.GetAsync();
        probes.ShouldBe(2);
    }
}
