using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Settings;

namespace Alcifra.Infrastructure.Persistence.Configurations;

/// <summary>Platform-wide settings (owner decision 2026-12-05, #2615): one row per key. The concurrency token is wired
/// centrally like every IConcurrencyTracked entity's (ADR 0878).</summary>
public class PlatformSettingConfiguration : IEntityTypeConfiguration<PlatformSetting>
{
    public void Configure(EntityTypeBuilder<PlatformSetting> builder)
    {
        builder.ToTable("PlatformSettings");
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Key).IsRequired().HasMaxLength(100);
        builder.HasIndex(s => s.Key).IsUnique();
        builder.Property(s => s.Value).IsRequired().HasMaxLength(500);
        builder.Property(s => s.UpdatedAt).IsRequired();
    }
}
