using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The facets of <see cref="ReleasedSubdomain"/>.</summary>
internal sealed class ReleasedSubdomainConfiguration : IEntityTypeConfiguration<ReleasedSubdomain>
{
    public void Configure(EntityTypeBuilder<ReleasedSubdomain> e)
    {
        e.ToTable("ReleasedSubdomains");
        e.HasKey(x => x.Name);

        e.Property(x => x.Name).HasMaxLength(CustomerBrand.SubdomainMaxLength);
        e.Property(x => x.OwnerId).HasMaxLength(255).IsRequired();
    }
}
