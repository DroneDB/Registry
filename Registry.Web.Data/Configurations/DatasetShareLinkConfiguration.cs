using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The facets, the indexes, the concurrency token and the dataset relationship of <see cref="DatasetShareLink"/>.</summary>
internal sealed class DatasetShareLinkConfiguration : IEntityTypeConfiguration<DatasetShareLink>
{
    public void Configure(EntityTypeBuilder<DatasetShareLink> e)
    {
        e.ToTable("DatasetShareLinks");
        e.HasKey(x => x.Id);

        e.Property(x => x.Token).HasMaxLength(DatasetShareLink.TokenLength).IsRequired();
        e.Property(x => x.Name).HasMaxLength(DatasetShareLink.NameMaxLength);
        e.Property(x => x.PasswordHash).HasMaxLength(256);

        // The facet of a user name (Identity)
        e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();

        // The address names one link
        e.HasIndex(x => x.Token).IsUnique();

        // The version the writer read must still be the stored one: the update is "WHERE Version = <read>"
        e.Property(x => x.Version).IsConcurrencyToken();

        e.HasOne(x => x.Dataset)
            .WithMany()
            .HasForeignKey(x => x.DatasetId)
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);
    }
}
