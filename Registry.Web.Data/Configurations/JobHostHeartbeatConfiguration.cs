using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Registry.Web.Data.Models;

namespace Registry.Web.Data.Configurations;

/// <summary>Column facets of <see cref="JobHostHeartbeat"/>. The table has one row per machine: its key is enough.</summary>
internal sealed class JobHostHeartbeatConfiguration : IEntityTypeConfiguration<JobHostHeartbeat>
{
    public void Configure(EntityTypeBuilder<JobHostHeartbeat> e)
    {
        e.HasKey(x => x.Machine);
        e.Property(x => x.Machine).HasMaxLength(255);
        e.Property(x => x.Role).HasMaxLength(32);
        e.Property(x => x.Version).HasMaxLength(128);
    }
}
