using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The facets and the indexes of <see cref="CustomerBrand"/>.</summary>
internal sealed class CustomerBrandConfiguration : IEntityTypeConfiguration<CustomerBrand>
{
    public void Configure(EntityTypeBuilder<CustomerBrand> e)
    {
        e.ToTable("CustomerBrands");
        e.HasKey(x => x.Id);

        // The facet of Organization.OwnerId
        e.Property(x => x.OwnerId).HasMaxLength(255).IsRequired();
        e.Property(x => x.Name).HasMaxLength(CustomerBrand.NameMaxLength).IsRequired();
        e.Property(x => x.AccentColor).HasMaxLength(CustomerBrand.AccentColorLength).IsRequired();
        e.Property(x => x.Subdomain).HasMaxLength(CustomerBrand.SubdomainMaxLength);
        e.Property(x => x.Version).IsConcurrencyToken();

        // One brand for each owner, and one owner for each name (a brand without a name has none to compare)
        e.HasIndex(x => x.OwnerId).IsUnique();
        e.HasIndex(x => x.Subdomain).IsUnique();
    }
}
