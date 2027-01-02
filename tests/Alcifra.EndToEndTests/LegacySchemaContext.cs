using Alcifra.Application.Abstractions;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Alcifra.EndToEndTests;

/// <summary>
/// A context for the MIGRATION tests' older schemas: today's model minus the columns that arrived AFTER the revision
/// under test, so a fixture row can be written at that revision without the INSERT naming a column the database does
/// not have yet.
/// </summary>
/// <remarks>
/// The migration tests deliberately stop at an older migration, then seed the rows the migration acts on. Seeding
/// through today's model means EF writes every mapped column — including ones added later — and the insert failed
/// with <c>42703</c> the moment the runtime-brand columns landed (ADR 1103). The ignore list below is the mirror of
/// the raw-SQL workaround those same tests already use for columns REMOVED from the model: one direction is SQL, the
/// other is this. When a later additive column breaks the same insert, add it here (or write that row in SQL).
/// </remarks>
internal sealed class LegacySchemaContext(
    DbContextOptions<AlcifraDbContext> options, ICurrentTenantAccessor currentTenantAccessor)
    : AlcifraDbContext(options, currentTenantAccessor)
{
    /// <summary>
    /// The context for WRITING a fixture row at the older schema. Run the MIGRATIONS through the ordinary
    /// <see cref="AlcifraDbContext"/>: EF looks for migrations in the context type's own assembly, and this type's is
    /// the test project, so <c>MigrateAsync("…")</c> here would answer "the migration was not found".
    /// </summary>
    public static LegacySchemaContext For(string connectionString, Guid? tenantId = null) =>
        new(
            new DbContextOptionsBuilder<AlcifraDbContext>().UseNpgsql(connectionString).Options,
            new CurrentTenantAccessor { TenantId = tenantId });

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Runtime brand (ADR 1103): Tenants.BrandPackId/BrandPalette/AllowUserPaletteOverride and Users.BrandPalette.
        modelBuilder.Entity<Tenant>()
            .Ignore(t => t.BrandPackId)
            .Ignore(t => t.BrandPalette)
            .Ignore(t => t.AllowUserPaletteOverride);
        modelBuilder.Entity<User>().Ignore(u => u.BrandPalette);

        // The push server's tenant override (ADR 1133, #2621): additive like the brand columns, and written by the
        // same fixtures at a revision that predates it.
        modelBuilder.Entity<Tenant>().Ignore(t => t.PushServerUrl);

        // Client diagnostics (#2684, ADR 1146): additive like the rest, and the insert that broke first (42703 on
        // Tenants."ClientDiagnosticsLevel", caught on main — the migration tests run only in the heavy tier).
        modelBuilder.Entity<Tenant>().Ignore(t => t.ClientDiagnosticsLevel);
        modelBuilder.Entity<User>().Ignore(u => u.ClientDiagnosticsLevelOverride).Ignore(u => u.ClientDiagnosticsForced);

        // The phone's one-PIN-per-session policy (ADR 1160, #2774): the same shape a third time — 42703 on
        // Tenants."PinOncePerSession" in the two migration tests, which the heavy tier caught within the hour.
        modelBuilder.Entity<Tenant>().Ignore(t => t.PinOncePerSession);

        // Closed-token system notification text (#2472, ADR 1209): additive columns on Notifications, ignored by the
        // old-schema fixture that writes a retirement notification at a revision predating them.
        modelBuilder.Entity<Domain.Notifications.Notification>()
            .Ignore(n => n.SystemTitleToken)
            .Ignore(n => n.SystemBodyToken)
            .Ignore(n => n.SystemArguments);

        // Preferred outbound-e-mail language (#2472): an additive Users column like the rest; ignored by fixtures
        // written at a revision that predates it.
        modelBuilder.Entity<User>().Ignore(u => u.PreferredLanguage);

        // Offline-signing certificates (ADR 1230, #2951): a Tenant switch and the EnrolledCertificates purpose/device
        // columns, additive like the rest and ignored by fixtures written at an earlier revision.
        modelBuilder.Entity<Tenant>().Ignore(t => t.CertificateOfflineSigningSelfServiceEnabled);
        modelBuilder.Entity<Domain.Certificates.EnrolledCertificate>()
            .Ignore(c => c.Purpose)
            .Ignore(c => c.DeviceId)
            .Ignore(c => c.DeviceName);

        // Offline write-back (ADR 1230 slice 3, #2951): the tenant's write-back switch is additive too; fixtures at
        // an earlier revision write a Tenant row without it.
        modelBuilder.Entity<Tenant>().Ignore(t => t.OfflineWriteBackAllowed);

        // Source-exporter batch migration (ADR 1231/1241, #2979): the tenant's migration switch is additive like the
        // rest; the migration fixtures write Tenant rows at revisions that predate it (42703 caught on main CI).
        modelBuilder.Entity<Tenant>().Ignore(t => t.MigrationEnabled);

        // Software-composite-only reader addressing (#2738, ADR 1253): the tenant switch is additive too, and the
        // migration fixtures write Tenant rows at revisions that predate it.
        modelBuilder.Entity<Tenant>().Ignore(t => t.CertificateSoftwareCompositeOnly);

        // External account domains (ADR 1294): additive too; fixtures at earlier revisions write a Tenant row
        // without it (42703 caught on the E2E leg).
        modelBuilder.Entity<Tenant>().Ignore(t => t.AllowExternalAccountDomains);

        // Chat message edit history (#2952, ADR 1251): edited-at and concurrency token are additive on ChatMessages,
        // and the revision table is new; fixtures at an earlier revision write neither.
        modelBuilder.Entity<Domain.Documents.ChatMessage>()
            .Ignore(c => c.EditedAt)
            .Ignore(c => c.ConcurrencyToken);
        modelBuilder.Ignore<Domain.Documents.ChatMessageRevision>();
    }
}
