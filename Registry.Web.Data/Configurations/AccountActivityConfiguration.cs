using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The facets and the index of <see cref="AccountActivity"/>, which has no relationship: it is a log.</summary>
internal sealed class AccountActivityConfiguration : IEntityTypeConfiguration<AccountActivity>
{
    public void Configure(EntityTypeBuilder<AccountActivity> e)
    {
        e.ToTable("AccountActivities");
        e.HasKey(x => x.Id);

        // The facet of Organization.OwnerId
        e.Property(x => x.OwnerId).HasMaxLength(255).IsRequired();
        e.Property(x => x.ActorName).HasMaxLength(AccountActivity.NameMaxLength).IsRequired();
        e.Property(x => x.Action).HasMaxLength(AccountActivity.ActionMaxLength).IsRequired();
        e.Property(x => x.Target).HasMaxLength(AccountActivity.NameMaxLength).IsRequired();
        e.Property(x => x.OrganizationSlug).HasMaxLength(128);

        // The log of one owner, by time
        e.HasIndex(x => new { x.OwnerId, x.AtUtc });
    }
}
