using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The key, the facets, the unique title, the concurrency token and the organization relationship of <see cref="OrganizationProcessingNode"/>.</summary>
internal sealed class OrganizationProcessingNodeConfiguration : IEntityTypeConfiguration<OrganizationProcessingNode>
{
    public void Configure(EntityTypeBuilder<OrganizationProcessingNode> e)
    {
        e.HasKey(x => x.NodeId);
        e.Property(x => x.NodeId).HasMaxLength(24);

        // The facet of Organization.Slug
        e.Property(x => x.OrgSlug).HasMaxLength(128).IsRequired();

        e.Property(x => x.Title).HasMaxLength(OrganizationProcessingNode.TitleMaxLength).IsRequired();
        e.Property(x => x.TitleKey).HasMaxLength(OrganizationProcessingNode.TitleMaxLength).IsRequired();
        e.Property(x => x.Url).HasMaxLength(OrganizationProcessingNode.UrlMaxLength).IsRequired();

        // Ciphertext of Data Protection: larger than the token it holds
        e.Property(x => x.ProtectedToken).HasMaxLength(8192);
        e.Property(x => x.Provider).HasMaxLength(64);
        e.Property(x => x.VerifyError).HasMaxLength(256);

        // User names, as UpdatedBy of the report settings
        e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();
        e.Property(x => x.UpdatedBy).HasMaxLength(256).IsRequired();

        // The version the writer read must still be the stored one: the update is "WHERE Version = <read>"
        e.Property(x => x.Version).IsConcurrencyToken();

        // A title is told once per organization. Its first column serves the list of an organization's nodes and the foreign key
        e.HasIndex(x => new { x.OrgSlug, x.TitleKey }).IsUnique();

        e.HasOne<Organization>()
            .WithMany()
            .HasForeignKey(x => x.OrgSlug)
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
    }
}
