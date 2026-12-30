using Registry.Adapters.Testing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Hangfire;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using NUnit.Framework;
using Registry.Web.Data;
using Registry.Web.Services.HeavyTasks.NodeOdx;
using Registry.Web.Services.HeavyTasks.Ports;
using Registry.Web.Services.Ports;
using Registry.Web.Test.Support;
using Registry.Web.Utilities;
using Shouldly;

namespace Registry.Web.Test;

/// <summary>
/// Regression tests asserting the processing-node container registers every service the
/// heavy tools resolve at runtime. Guards against the class of bug where a tool calls
/// <c>GetRequiredService</c> for a service that is only registered on the full web host
/// (e.g. the historical <c>IUtils</c>/<c>IObjectsManager</c> failures).
/// </summary>
/// <remarks>
/// The node container is built through the same <c>AddProcessingNodeServices</c> extension
/// used by <c>Program.RunAsProcessingNode</c>, so a missing registration fails here instead
/// of at runtime on a deployed processing node.
/// </remarks>
[TestFixture]
public class ProcessingNodeDiCompletenessTests
{
    private static ServiceProvider BuildNodeProvider(Action<IServiceCollection>? configure = null,
        InstanceType? role = null, string? identityConnection = null, string? registryConnection = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                // Registration-only unless a test gives a database; the Sqlite provider never opens the default here.
                ["ConnectionStrings:RegistryConnection"] = registryConnection ?? "Data Source=:memory:",
                ["ConnectionStrings:IdentityConnection"] = identityConnection,
                // The options are validated when a service reads them
                ["AppSettings:DatasetsPath"] = "./datasets",
                ["AppSettings:CachePath"] = "./cache",
                // As RegistryHost sets it for the role
                [Program.InstanceTypeKey] = role?.ToString()
            })
            .Build();

        // Defaults: Sqlite registry provider and no cache provider (in-memory distributed
        // cache + NullCacheKeyScanner), so no external resources are required.
        var services = new ServiceCollection();
        services.AddLogging();
        // As the processing-node host (RegistryHost): libddb's runtime first (the fake: no native library here)
        services.AddDdbRuntime<FakeDdbRuntime>();
        services.AddProcessingNodeServices(configuration);
        // As AddRegistryJobs (Hangfire) on every job host: the configured job storage
        services.AddSingleton<JobStorage>(new Hangfire.InMemory.InMemoryStorage());
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [Test]
    public void EveryJobHost_KeepsTheDataProtectionKeyRing_InTheRegistryDatabase()
    {
        // The keys encrypt the node tokens stored for months in the registry database: they live, and are backed up, with
        // it. A process-local folder (the default) or the cache would lose them, and every stored token with them.
        using var provider = BuildNodeProvider();

        var repository = provider.GetRequiredService<IOptions<KeyManagementOptions>>().Value.XmlRepository;

        repository.ShouldBeOfType<EntityFrameworkCoreXmlRepository<RegistryContext>>();
    }

    [Test]
    public void ProcessingNode_RegistersDatasetCacheInvalidator()
    {
        using var provider = BuildNodeProvider();
        using var scope = provider.CreateScope();

        // Resolved at runtime by ArchiveExtractTool and RescanIndexTool.
        var invalidator = scope.ServiceProvider.GetService<IDatasetCacheInvalidator>();

        invalidator.ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_InjectsTheBuildProgress_IntoTheBuildJobs()
    {
        using var provider = BuildNodeProvider(s => s.AddSingleton(Mock.Of<IBackgroundJobClient>()));
        using var scope = provider.CreateScope();

        // FR-PRC-42: DdbJobs takes the progress as an optional parameter, so a missing registration would turn it off silently
        DdbJobsCompositionTests.ProgressOf(scope.ServiceProvider.GetRequiredService<Registry.Web.Services.Jobs.DdbJobs>())
            .ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_RegistersTheSystemDatasetCreation()
    {
        using var provider = BuildNodeProvider();
        using var scope = provider.CreateScope();

        // Resolved at runtime by PhotogrammetryTool, which creates the dataset for its results in the worker (D-031)
        scope.ServiceProvider.GetService<Registry.Web.Services.Datasets.DatasetCreation>().ShouldNotBeNull();
    }

    // The node sends the build and task e-mails, which wear the brand of the customer they are about
    [Test]
    public void ProcessingNode_ComposesTheNotificationEmails()
    {
        using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IBuildNotificationComposer>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<ITaskNotificationComposer>().ShouldNotBeNull();
    }

    // FR-XC-26, D-039: the tools that add files read the storage quota of the owner of the organization on the worker, so
    // the node registers the one IStorageQuota (it needs no current user)
    [Test]
    public void ProcessingNode_RegistersTheStorageQuota()
    {
        using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<IStorageQuota>()
            .ShouldBeOfType<Registry.Web.Services.Adapters.StorageQuota>();
    }

    // The nodes users add are resolved on the host that runs a task as well as on the web host: their URL rules, the
    // encryption of their tokens (on the key ring both share) and the probe
    [Test]
    public void ProcessingNode_RegistersTheServicesOfTheNodesUsersAdd()
    {
        // The key ring is a table of the registry database, migrated as the web server migrates it
        using var database = new KeyRingDatabase();
        using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode, registryConnection: database.ConnectionString);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<NodeUrlPolicy>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<NodeCapabilityProbe>().ShouldNotBeNull();
        var protector = scope.ServiceProvider.GetRequiredService<INodeCredentialProtector>();
        protector.Unprotect(protector.Protect("a token")).ShouldBe("a token");
    }

    // The host that runs a task finds the node a task names with the resolver; the roles of a user are the web host's
    [Test]
    public void ProcessingNode_ResolvesTheNodesOfAnOrganization_WithoutAUser()
    {
        using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<ProcessingNodeResolver>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<OrganizationNodeStore>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<UserNodeAvailability>().ShouldNotBeNull();
        scope.ServiceProvider.GetService<Registry.Web.Services.Processing.UserNodeAccess>().ShouldBeNull();
    }

    // A task on a shared-token node runs with the token of its requester: the host that runs it reads that token and records
    // that the node answered to it, with what a task needs and nothing of the web host's
    [Test]
    public void ProcessingNode_ReadsAndVerifiesThePersonalTokenOfTheRequester_WithoutTheWebHostsServices()
    {
        using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode);
        using var scope = provider.CreateScope();

        scope.ServiceProvider.GetRequiredService<UserNodeCredentialStore>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<NodeVerificationWriter>().ShouldNotBeNull();
        scope.ServiceProvider.GetService<Registry.Web.Services.Processing.UserNodeCredentialManager>().ShouldBeNull();
        scope.ServiceProvider.GetService<Registry.Web.Services.Processing.OrganizationNodeImporter>().ShouldBeNull();
    }

    // Every request to a node a user added goes through the client whose connections the policy of the user-defined nodes
    // checks: the registered client refuses a loopback node, and a plain request to the same address is not refused by it
    [Test]
    public async Task ProcessingNode_ReachesAUserNodeOnlyThroughTheGuardedClient()
    {
        using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode);
        var client = provider.GetRequiredService<INodeOdxClient>();

        var ex = await Should.ThrowAsync<NodeOdxRefusedException>(async () => await client.ProbeInfoAsync(
            new NodeOdxEndpoint("probe", "http://127.0.0.1:1", null, null, Guarded: true), CancellationToken.None));
        ex.Refusal.ShouldBe(NodeOdxRefusal.PrivateNetwork);

        // A configured node keeps today's client: the refused connection is a plain failure, not a refusal of the guard
        var plain = await Should.ThrowAsync<HttpRequestException>(async () => await client.ProbeInfoAsync(
            new NodeOdxEndpoint("config", "http://127.0.0.1:1", null, null), CancellationToken.None));
        plain.ShouldNotBeOfType<NodeOdxRefusedException>();
    }

    [Test]
    public void ProcessingNode_AllHeavyToolsActivate()
    {
        using var provider = BuildNodeProvider();
        using var scope = provider.CreateScope();

        // Activating every registered tool proves their constructor dependencies are all
        // present on the node. Tools that resolve further services at runtime (via a child
        // scope) are covered by the explicit assertions above.
        var tools = scope.ServiceProvider.GetServices<IHeavyTool>().ToList();

        tools.ShouldNotBeEmpty();
        tools.ShouldAllBe(t => t != null);
    }

    [Test]
    public void ProcessingNode_HeavyToolsActivateWithoutTheJobStorage()
    {
        // The Hangfire filters are installed from inside Hangfire's configuration (InstallJobFilters),
        // and the queue routing filter takes the tool registry: a tool whose construction needs the job
        // storage re-enters that configuration ("Console is already initialized" at the host start)
        using var provider = BuildNodeProvider(s => s.AddSingleton<JobStorage>(_ =>
            throw new InvalidOperationException("A heavy tool needs the job storage to be constructed")));
        using var scope = provider.CreateScope();

        Should.NotThrow(() => scope.ServiceProvider.GetRequiredService<IHeavyToolRegistry>());
        scope.ServiceProvider.GetServices<IHeavyTool>().ShouldNotBeEmpty();
    }

    [Test]
    public void ProcessingNode_RegistersDatasetIndexQueue()
    {
        using var provider = BuildNodeProvider();
        using var scope = provider.CreateScope();

        // The IndexReconciliationService recurring job (registered on this host too, since
        // HangfireJobsInitializer runs on every job-executing host) re-enqueues unindexed
        // files through this singleton.
        var queue = scope.ServiceProvider.GetService<IDatasetIndexQueue>();

        queue.ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_ActivatesIndexReconciliationService()
    {
        using var provider = BuildNodeProvider();
        using var scope = provider.CreateScope();

        var service = scope.ServiceProvider.GetService<Registry.Web.Services.Adapters.IndexReconciliationService>();

        service.ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_ActivatesAbandonedShareBatchesService()
    {
        // The recurring job that rolls back an abandoned /upload batch (FR-UPL-01, D-049) runs on every job host; its
        // dataset removal enqueues the cleanup job through the Hangfire client of the job storage
        using var provider = BuildNodeProvider(s => s.AddSingleton(Mock.Of<IBackgroundJobClient>()));
        using var scope = provider.CreateScope();

        var service = scope.ServiceProvider.GetService<Registry.Web.Services.Adapters.AbandonedShareBatchesService>();

        service.ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_ActivatesTheUpdateCheck_AndHasTheInstanceIdentityTask()
    {
        // The update e-mail sends through IEmailService, whose queue is the Hangfire client of the job storage
        using var provider = BuildNodeProvider(s => s.AddSingleton(Mock.Of<IBackgroundJobClient>()));
        using var scope = provider.CreateScope();

        // The recurring job is activated by its interface; the identity is created by a startup task of every job host
        scope.ServiceProvider.GetRequiredService<IUpdateCheckService>().ShouldBeOfType<Registry.Web.Services.UpdateCheck.UpdateCheckService>();
        scope.ServiceProvider.GetServices<Registry.Web.Hosting.IStartupTask>()
            .ShouldContain(task => task.GetType().Name == "InstanceIdInitializer");
        scope.ServiceProvider.GetRequiredService<IHttpClientFactory>().CreateClient(Registry.Web.Services.UpdateCheck.UpdateCheckClient.HttpClientName)
            .Timeout.ShouldBe(Registry.Web.Services.UpdateCheck.UpdateCheckClient.Timeout);
    }

    [TestCase(typeof(Registry.Web.Services.Jobs.DdbJobs))]
    [TestCase(typeof(Registry.Web.Services.Jobs.FileJobs))]
    [TestCase(typeof(Registry.Web.Services.Adapters.ImageMetadataCheckService))] // The manual check of the image metadata, on the default queue
    [TestCase(typeof(Registry.Web.Services.Adapters.VideoRescanService))] // The manual rescan of the videos, on the default queue
    [TestCase(typeof(Registry.Web.Services.Jobs.ExpiredRecurringJobsSweep))]
    [TestCase(typeof(Registry.Web.Services.Jobs.HealthCheckJob))]
    [TestCase(typeof(HangfireUtils))]
    [TestCase(typeof(Registry.Web.Services.HeavyTasks.Adapters.HeavyTaskJobWrapper))]
    [TestCase(typeof(Registry.Web.Services.RemoteImport.RemoteImportJob))] // Queued by the web host
    [TestCase(typeof(Registry.Web.Services.BuildNotifications.BuildNotificationDigestJob))] // With the dataset access check
    [TestCase(typeof(Registry.Web.Services.TaskNotifications.TaskNotifier))] // The state filter of the node tells a task that ended (FR-PRC-40)
    public void ProcessingNode_ActivatesTheJobClasses(Type jobClass)
    {
        // Hangfire's activator creates a job's class from the job scope: the stored shapes too
        using var provider = BuildNodeProvider(s => s.AddSingleton(Mock.Of<IBackgroundJobClient>()));
        using var scope = provider.CreateScope();

        Microsoft.Extensions.DependencyInjection.ActivatorUtilities
            .GetServiceOrCreateInstance(scope.ServiceProvider, jobClass).ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_ActivatesIndexRescanService()
    {
        // The system rescan job runs on the default queue, which processing nodes serve too.
        // A node gets the Hangfire client from AddHangfireProvider, which needs real storage.
        using var provider = BuildNodeProvider(s => s.AddSingleton(Mock.Of<IBackgroundJobClient>()));
        using var scope = provider.CreateScope();

        var service = scope.ServiceProvider.GetService<Registry.Web.Services.Adapters.IndexRescanService>();

        service.ShouldNotBeNull();
    }

    [Test]
    public void ProcessingNode_TellsTheAdministrators_FromTheIdentityDatabaseItShares()
    {
        using var provider = BuildNodeProvider(s => s.AddSingleton(Mock.Of<IBackgroundJobClient>()), InstanceType.ProcessingNode);
        using var scope = provider.CreateScope();

        // The update check job runs on whichever node serves the default queue: the node has no authentication, so the
        // notifier needs the identity database registered for it
        scope.ServiceProvider.GetRequiredService<IUpdateNotifier>().ShouldBeOfType<Registry.Web.Services.UpdateCheck.UpdateNotifier>();
        scope.ServiceProvider.GetRequiredService<IAdminRecipients>().ShouldBeOfType<Registry.Web.Services.Adapters.IdentityAdminRecipients>();
        scope.ServiceProvider.GetService<Registry.Web.Identity.ApplicationDbContext>().ShouldNotBeNull();
    }

    [Test]
    public async Task ProcessingNode_ReadsTheAdministratorsOfTheDatabaseTheWebHostMigrated()
    {
        var folder = Path.Combine(Path.GetTempPath(), "registry-node-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var connection = $"Data Source={Path.Combine(folder, "identity.db")};Mode=ReadWriteCreate;Pooling=False";

        try
        {
            // What the web host left in the shared database
            await using (var web = new Registry.Web.Identity.ApplicationDbContext(
                             new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Registry.Web.Identity.ApplicationDbContext>()
                                 .UseSqlite(connection).Options))
            {
                await web.Database.EnsureCreatedAsync();
                var admin = new Microsoft.AspNetCore.Identity.IdentityRole("admin") { NormalizedName = "ADMIN" };
                web.Roles.Add(admin);
                web.Users.Add(new Registry.Web.Identity.Models.User { Id = "u1", UserName = "root", Email = "root@example.com" });
                web.UserRoles.Add(new Microsoft.AspNetCore.Identity.IdentityUserRole<string> { UserId = "u1", RoleId = admin.Id });
                await web.SaveChangesAsync();
            }

            using var provider = BuildNodeProvider(role: InstanceType.ProcessingNode, identityConnection: connection);
            using var scope = provider.CreateScope();

            var recipients = await scope.ServiceProvider.GetRequiredService<IAdminRecipients>().GetAsync(default);

            recipients.Select(r => r.Address).ShouldBe(["root@example.com"]);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [TestCase(InstanceType.Default)]
    [TestCase(InstanceType.WebServer)]
    [TestCase(InstanceType.ProcessingNode)]
    public void EveryJobHost_RegistersTheIdentityDatabaseOnce(InstanceType role)
    {
        // The web host's authentication (AddRegistryAuth) reuses this registration: a second one would configure the context twice
        var registrations = 0;
        using var provider = BuildNodeProvider(s =>
        {
            registrations = s.Count(d => d.ServiceType == typeof(DbContextOptions<Registry.Web.Identity.ApplicationDbContext>));
            s.AddSingleton(Mock.Of<IBackgroundJobClient>());
        }, role);
        using var scope = provider.CreateScope();

        registrations.ShouldBe(1);
        scope.ServiceProvider.GetService<Registry.Web.Identity.ApplicationDbContext>().ShouldNotBeNull();
        scope.ServiceProvider.GetRequiredService<IAdminRecipients>().ShouldBeOfType<Registry.Web.Services.Adapters.IdentityAdminRecipients>();
    }
}
