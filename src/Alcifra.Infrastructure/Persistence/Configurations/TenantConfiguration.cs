using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Alcifra.Domain.Tenants;

namespace Alcifra.Infrastructure.Persistence.Configurations;

public class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.HasKey(t => t.Id);
        builder.Property(t => t.Name).IsRequired().HasMaxLength(200);

        // The property is the UNATTESTED admission (ADR 1158): it admits any certificate with no evidence, hardware or
        // software, so its old name ("Hardware") lied. The COLUMN keeps the historical name: renaming it would need an
        // expand/contract round trip (ADR 1156) for an identifier nothing reads, so only the model's name changes.
        builder.Property(t => t.CertificateUnattestedAllowed).HasColumnName("CertificateUnattestedHardwareAllowed");
        // Offline-signing self-enrolment (ADR 1230): off by default so every existing tenant receives false.
        builder.Property(t => t.CertificateOfflineSigningSelfServiceEnabled).HasDefaultValue(false);
        // Stage 3 of the post-quantum reader retirement (#2738, ADR 1253): off by default so every existing tenant
        // receives false.
        builder.Property(t => t.CertificateSoftwareCompositeOnly).HasDefaultValue(false);

        // Default OCR languages (ADR "Per-tenant / per-version OCR languages"). NOT NULL with a store default
        // so the migration backfills existing tenants; new tenants get it from the entity initializer.
        builder.Property(t => t.DefaultOcrLanguages)
            .IsRequired()
            .HasMaxLength(200)
            .HasDefaultValue(Alcifra.Domain.Documents.OcrLanguages.Default);

        // Audit-log retention + the tamper-evidence chain's retained-window checkpoint (ADR "Audit trail
        // retention and purge"). Store defaults so the migration backfills existing tenants; new tenants get
        // them from the entity initializer.
        builder.Property(t => t.AuditRetentionDays).HasDefaultValue(365);

        // Stale-check-out auto-release threshold (ADR "Stale check-out auto-release sweep"). Store default 0
        // (disabled) so the migration backfills existing tenants; new tenants get it from the entity default.
        builder.Property(t => t.CheckoutTtlDays).HasDefaultValue(0);
        builder.Property(t => t.CheckoutWarningDays).HasDefaultValue(1);

        // HasDefaultValue, not just the C# initializer (#793): the initializer applies only to NEW rows built
        // in this process; the store default is what EXISTING tenants receive when the column is added. Without
        // it the migration writes DEFAULT false and every pre-upgrade tenant seeds its new users mail-only —
        // the opposite of the decision.
        builder.Property(t => t.ImapShowAllDocumentsDefault).HasDefaultValue(true);

        // External links (ADR 0546). HasDefaultValue, not just the C# initializer: the initializer only applies to
        // objects created in code, so without these an EXISTING tenant would be migrated to 0 — which would mean
        // "links may expire at most 0 days out" and silently make the feature unusable for every tenant that
        // predates it. AllowExternalLinks stays false by design, so the caps only matter once someone opts in —
        // the DEMO tenant is the one exception, switched on by DemoDataSeeder so the kiosk can show the feature.
        builder.Property(t => t.ExternalLinkMaxDays).HasDefaultValue(180);
        // Account addresses live on verified identity domains unless a tenant explicitly admits outside domains
        // (ADR 1294). Store default false so every existing tenant keeps the strict default.
        builder.Property(t => t.AllowExternalAccountDomains).HasDefaultValue(false);
        builder.Property(t => t.ExternalLinkDefaultAccesses).HasDefaultValue(5);

        // WORM Object Lock retention mode (ADR "WORM / immutable document versions"). Store default Governance
        // (0) so the migration backfills existing tenants; new tenants get it from the entity default.
        builder.Property(t => t.WormLockMode).HasDefaultValue(Alcifra.Domain.Tenants.WormLockMode.Governance);

        // Tenant-wide require-MFA policy (ADR "MFA require-policy + TOTP secret encryption"). Store default
        // false so the migration backfills existing tenants; new tenants get it from the entity default.
        builder.Property(t => t.RequireMfa).HasDefaultValue(false);
        // Passwordless passkey sign-in is allowed by default (ADR "Passwordless passkey login on by default"). Store
        // default true so the migration backfills existing tenants to true; new tenants get it from the entity default.
        builder.Property(t => t.AllowPasskeyLogin).HasDefaultValue(true);
        // Runtime tenant branding (ADR 1103, #2408): the pack id names a directory under the installation's
        // Brand:PacksDirectory; null keeps the installation's own compiled brand. The palette is a colorVariants id.
        builder.Property(t => t.BrandPackId).HasMaxLength(64);
        // The tenant's push server override (owner decision 2026-12-05, #2615): null inherits the platform default.
        builder.Property(t => t.PushServerUrl).HasMaxLength(500);
        builder.Property(t => t.BrandPalette).HasMaxLength(32);
        builder.Property(t => t.AllowUserPaletteOverride).HasDefaultValue(false);
        builder.Property(t => t.AuditChainStartSequence).HasDefaultValue(0L);
        // Audit-log WORM archive checkpoint (ADR "Audit-log WORM"). Store default -1 (nothing archived) so the
        // migration backfills existing tenants; new tenants get it from the entity default.
        builder.Property(t => t.AuditWormArchivedThrough).HasDefaultValue(-1L);
        builder.Property(t => t.AuditWebhookDeliveredThrough).HasDefaultValue(-1L);
        builder.Property(t => t.AuditWebhookLastError).HasMaxLength(500);
        builder.Property(t => t.AuditChainStartPreviousHash)
            .IsRequired()
            .HasMaxLength(64)
            .HasDefaultValue(Alcifra.Domain.Audit.AuditChain.GenesisHash);

        // Unique among Active tenants only — a deactivated tenant (mid-grace-period, see ADR "Tenant
        // offboarding / deletion flow") doesn't reserve its name (see ADR "Tenant name uniqueness").
        // TenantStatus.Active's underlying value is 0 — same technique as Repository.Name (ADR
        // "Repository name uniqueness").
        builder.HasIndex(t => t.Name)
            .IsUnique()
            .HasFilter("\"Status\" = 0");

        // Defense-in-depth backstop keeping Status and DeactivatedAt from drifting out of sync — see ADR
        // "Status/DeactivatedAt consistency for Tenant and Repository".
        builder.ToTable(t => t.HasCheckConstraint(
            "CK_Tenants_Status_DeactivatedAt",
            "(\"Status\" = 0 AND \"DeactivatedAt\" IS NULL) OR (\"Status\" = 1 AND \"DeactivatedAt\" IS NOT NULL)"));

        // The phone's offline-cache policy (#1742). HasDefaultValue so existing tenants get "everything allowed" (the
        // owner's default), not the CLR default false. The CHECKs keep the two exclusive modes to their three values and
        // the background unlock within a day: the database refuses what no client can do anything sensible with.
        builder.Property(t => t.OfflineCacheAllowed).HasDefaultValue(true);
        builder.Property(t => t.OfflineWriteBackAllowed).HasDefaultValue(true);
        // Source-exporter migration operations (ADR 1231 slice 3): off until an administrator enables it.
        builder.Property(t => t.MigrationEnabled).HasDefaultValue(false);

        // Off unless an administrator turns it on (ADR 1160): the column is the policy's ONE authority since the
        // Encryption Module's per-tenant answer was retired.
        builder.Property(t => t.PinOncePerSession).HasDefaultValue(false);
        builder.Property(t => t.OfflineCacheNotifications).HasDefaultValue(true);
        builder.Property(t => t.OfflineCacheOpenedDocuments).HasDefaultValue(true);
        builder.Property(t => t.OfflineCacheChosenFolders).HasDefaultValue(true);
        builder.Property(t => t.OfflineCacheUnlockMode).HasDefaultValue(Alcifra.Domain.Tenants.OfflineCacheUnlockMode.UserChooses);
        builder.Property(t => t.OfflineCacheRefreshMode).HasDefaultValue(Alcifra.Domain.Tenants.OfflineCacheRefreshMode.UserChooses);
        builder.Property(t => t.OfflineCacheMaxUnlockedMinutes).HasDefaultValue(15);
        builder.ToTable(t =>
        {
            t.HasCheckConstraint("CK_Tenants_OfflineCacheUnlockMode", "\"OfflineCacheUnlockMode\" IN (0, 1, 2)");
            t.HasCheckConstraint("CK_Tenants_OfflineCacheRefreshMode", "\"OfflineCacheRefreshMode\" IN (0, 1, 2)");
            t.HasCheckConstraint("CK_Tenants_OfflineCacheMaxUnlockedMinutes", "\"OfflineCacheMaxUnlockedMinutes\" BETWEEN 1 AND 1440");
        });
    }
}
