using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Registry.Web.Data.Configurations;

/// <summary>
/// The table of the Data Protection key ring (<see cref="RegistryContext.DataProtectionKeys"/>). The entity is the one of
/// ASP.NET Core's EF Core key store, which reads and writes it: its shape stays the framework's (an identity key, the
/// friendly name and the XML of the key, unbounded), only named here.
/// </summary>
internal sealed class DataProtectionKeyConfiguration : IEntityTypeConfiguration<DataProtectionKey>
{
    public void Configure(EntityTypeBuilder<DataProtectionKey> e)
    {
        e.ToTable("DataProtectionKeys");
        e.HasKey(x => x.Id);
    }
}
