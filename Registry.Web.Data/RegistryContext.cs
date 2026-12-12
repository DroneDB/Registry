using Microsoft.EntityFrameworkCore;
using Registry.Web.Data.Models;

namespace Registry.Web.Data;

public class RegistryContext : DbContext
{
    public RegistryContext(DbContextOptions<RegistryContext> options)
        : base(options)
    {
    }

    /// <summary>For test doubles of the context (a mock stands in for it where no query is made); never used to query.</summary>
    protected RegistryContext()
    {
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(RegistryContext).Assembly);
        ProviderModelFacets.Apply(modelBuilder.Model, Database);
    }

    public DbSet<Organization> Organizations { get; set; }
    public DbSet<OrganizationUser> OrganizationsUsers { get; set; }
    public DbSet<Dataset> Datasets { get; set; }
    public DbSet<Batch> Batches { get; set; }

    public DbSet<JobIndex> JobIndices => Set<JobIndex>();

    /// <summary>The lines of the build notification e-mails, waiting or sent (the outbox).</summary>
    public DbSet<BuildNotification> BuildNotifications => Set<BuildNotification>();

    /// <summary>The report templates and annotation schema of the organizations that wrote them.</summary>
    public DbSet<OrganizationReportSettings> OrganizationReportSettings => Set<OrganizationReportSettings>();

    /// <summary>The NodeODX nodes organizations added for photogrammetry.</summary>
    public DbSet<OrganizationProcessingNode> OrganizationProcessingNodes => Set<OrganizationProcessingNode>();

    /// <summary>The tokens users stored for the shared-token nodes of the configuration.</summary>
    public DbSet<UserNodeCredential> UserNodeCredentials => Set<UserNodeCredential>();
}
