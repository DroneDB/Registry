using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Registry.Web.Data.Models;

namespace Registry.Web.Data;

public class RegistryContext : DbContext, IDataProtectionKeyContext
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

    /// <summary>The share links of the datasets.</summary>
    public DbSet<DatasetShareLink> DatasetShareLinks => Set<DatasetShareLink>();

    /// <summary>The invitations to the organizations that nobody has accepted or cancelled yet.</summary>
    public DbSet<OrganizationInvitation> OrganizationInvitations => Set<OrganizationInvitation>();

    /// <summary>The log of what was done to the people of each account.</summary>
    public DbSet<AccountActivity> AccountActivities => Set<AccountActivity>();

    /// <summary>The brands of the owner accounts, with their custom subdomains.</summary>
    public DbSet<CustomerBrand> CustomerBrands => Set<CustomerBrand>();

    /// <summary>The custom subdomains that were given up and cannot be taken yet.</summary>
    public DbSet<ReleasedSubdomain> ReleasedSubdomains => Set<ReleasedSubdomain>();

    public DbSet<JobIndex> JobIndices => Set<JobIndex>();

    /// <summary>What each host that runs jobs last said about itself.</summary>
    public DbSet<JobHostHeartbeat> JobHostHeartbeats => Set<JobHostHeartbeat>();

    /// <summary>The lines of the build notification e-mails, waiting or sent (the outbox).</summary>
    public DbSet<BuildNotification> BuildNotifications => Set<BuildNotification>();

    /// <summary>The report templates and annotation schema of the organizations that wrote them.</summary>
    public DbSet<OrganizationReportSettings> OrganizationReportSettings => Set<OrganizationReportSettings>();

    /// <summary>The NodeODX nodes organizations added for photogrammetry.</summary>
    public DbSet<OrganizationProcessingNode> OrganizationProcessingNodes => Set<OrganizationProcessingNode>();

    /// <summary>The tokens users stored for the shared-token nodes of the configuration.</summary>
    public DbSet<UserNodeCredential> UserNodeCredentials => Set<UserNodeCredential>();

    /// <summary>The receipts of the uploads that carry a client id (the outcome a client that lost the answer asks for).</summary>
    public DbSet<UploadReceiptRecord> UploadReceipts => Set<UploadReceiptRecord>();

    /// <summary>
    /// The ASP.NET Core Data Protection key ring every host of a deployment shares (the web server, the processing nodes):
    /// the keys that encrypt the stored node tokens, the credentials of queued imports and the account tokens of Identity.
    /// It is kept with the data it protects, so it is backed up and restored with it; never in a cache.
    /// </summary>
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
}
