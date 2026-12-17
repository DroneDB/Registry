using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>The key, the facets and the concurrency token of <see cref="UserNodeCredential"/>.</summary>
internal sealed class UserNodeCredentialConfiguration : IEntityTypeConfiguration<UserNodeCredential>
{
    public void Configure(EntityTypeBuilder<UserNodeCredential> e)
    {
        // The user comes first: the rows of a user are the ones listed and the ones removed with the user
        e.HasKey(x => new { x.UserId, x.ConfigNodeId });

        // The facet of the user id of the job index (JobIndexConfiguration)
        e.Property(x => x.UserId).HasMaxLength(128);
        e.Property(x => x.ConfigNodeId).HasMaxLength(64);

        // Ciphertext of Data Protection: larger than the token it holds
        e.Property(x => x.ProtectedToken).HasMaxLength(8192).IsRequired();
        e.Property(x => x.VerifyError).HasMaxLength(256);

        // The version the writer read must still be the stored one: the update is "WHERE Version = <read>"
        e.Property(x => x.Version).IsConcurrencyToken();
    }
}
