using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The key, the facets and the concurrency token of <see cref="UploadReceiptRecord"/>.</summary>
internal sealed class UploadReceiptRecordConfiguration : IEntityTypeConfiguration<UploadReceiptRecord>
{
    public void Configure(EntityTypeBuilder<UploadReceiptRecord> e)
    {
        e.ToTable("UploadReceipts");

        // One receipt per upload id in a dataset: the insert of a second one is refused, so two requests with one id
        // cannot both start the upload
        e.HasKey(x => new { x.OrgSlug, x.DsSlug, x.UploadId });

        // The facets of the slugs (Organization.Slug, Dataset.Slug) and of the upload id
        e.Property(x => x.OrgSlug).HasMaxLength(128);
        e.Property(x => x.DsSlug).HasMaxLength(128);
        e.Property(x => x.UploadId).HasMaxLength(64);
        e.Property(x => x.State).HasMaxLength(16).IsRequired();
        e.Property(x => x.Error).HasMaxLength(UploadReceiptRecord.ErrorMaxLength);

        // The nightly cleanup deletes by age
        e.HasIndex(x => x.UpdatedAtUtc);

        // The version the writer read must still be the stored one: the update is "WHERE Version = <read>"
        e.Property(x => x.Version).IsConcurrencyToken();
    }
}
