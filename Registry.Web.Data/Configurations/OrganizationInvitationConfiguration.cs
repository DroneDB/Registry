using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The facets, the indexes and the organization relationship of <see cref="OrganizationInvitation"/>.</summary>
internal sealed class OrganizationInvitationConfiguration : IEntityTypeConfiguration<OrganizationInvitation>
{
    public void Configure(EntityTypeBuilder<OrganizationInvitation> e)
    {
        e.ToTable("OrganizationInvitations");
        e.HasKey(x => x.Id);

        e.Property(x => x.OrganizationSlug).HasMaxLength(128).IsRequired();
        e.Property(x => x.Email).HasMaxLength(OrganizationInvitation.EmailMaxLength).IsRequired();
        e.Property(x => x.TokenHash).HasMaxLength(OrganizationInvitation.TokenHashMaxLength).IsRequired();

        // The facet of a user name (Identity)
        e.Property(x => x.InvitedBy).HasMaxLength(256).IsRequired();

        // One invitation for each address and organization
        e.HasIndex(x => new { x.OrganizationSlug, x.Email }).IsUnique();

        // The link of an e-mail finds its invitations
        e.HasIndex(x => x.TokenHash);

        e.HasOne(x => x.Organization)
            .WithMany()
            .HasForeignKey(x => x.OrganizationSlug)
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
    }
}
