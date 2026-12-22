using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.IntegrationTests;

// The data-preserving-migration guardrail (ADR "Data-preserving migrations"): a migration must not drop a table
// or column in its Up() — that loses data. Inspects each migration's actual EF UpOperations (robust, not a text
// scan). Two migrations predate the policy (pre-real-data, ADR 0200 era) and are grandfathered; any NEW
// destructive migration must be added here deliberately, with a documented reason — which is the reviewed act
// this test forces.
//
// Raw SQL counts too. A DropColumn/DropTable is what EF models as an operation, but `migrationBuilder.Sql` can
// delete just as much data while presenting as an opaque SqlOperation — which is how a full "DELETE FROM
// AuditEvents" passed this guard unremarked. Destructive verbs in raw SQL are therefore matched textually and
// need the same allowlist entry, so the gate can't be walked around by writing the destruction out by hand.
public class MigrationDataPreservationTests
{
    // Matched against the SQL of any SqlOperation in an Up(). Word-bounded so an INSERT of a row whose text
    // happens to contain "delete" doesn't trip it.
    private static readonly string[] DestructiveSqlVerbs = ["DELETE FROM", "TRUNCATE", "DROP TABLE", "DROP COLUMN"];

    private static readonly HashSet<string> DestructiveAllowlist = new()
    {
        // Reshaped the mask model before any real data existed.
        "20260712105112_AddMaskVersioning",
        // Repository/Document unification — removed the Repository entity (ADR 0200), no real deployment yet.
        "20260712201321_RepositoryDocumentUnification",
        // Scoped saved-search sharing (ADR 0425): folds the all-tenant SavedSearch.IsShared bool into the new
        // ShareScope enum (true → Everyone) and drops IsShared — data-preserving via a backfill before the drop.
        "20260723162456_AddSavedSearchScopedSharing",
        // Configurable sensitivity labels (ADR 0426→0427-era): replaces the Document.SensitivityLabel int enum
        // with a nullable FK to the new per-tenant SensitivityLabelDefinition — data-preserving (seeds the four
        // defaults + backfills by rank before the drop).
        "20260723202530_AddConfigurableSensitivityLabels",
        // Hash-chained audit log (ADR 0318): wipes AuditEvents, because pre-chain rows have no hash and could
        // never be verified — leaving them would make the chain unverifiable from its first link. Predates the
        // raw-SQL half of this guard and is recorded here now that the guard can see it.
        "20260717182120_AddAuditChain",
        // Renumbered chat kinds (ADR 0545): deletes the retired DocumentFiled rows, each of which duplicated the
        // VersionFiled row beside it — same document, same author, same moment. No thread loses information; it
        // stops each filing being announced twice.
        "20260807155503_RenumberChatMessageKinds",
        // External links are person-only (ADR 0546): drops ServiceAccount.CanCreateExternalLink and the link's
        // service-account creator column, and deletes any link a service account created — such a link cannot be
        // re-attributed to a person, and a live share whose creator cannot be named is the thing being prevented.
        "20260807164245_ExternalLinksArePersonOnly",
        // The booking is the .ics (ADR 0744): drops ResourceBookings.AppointmentDocumentId — its content
        // merged into BookingDocumentId, which now names the .ics itself. Owner-approved 2026-09-04 with
        // no user base to migrate; old-shape rows keep working as history, they only lose the second
        // pointer to a projection that no longer exists apart from the booking.
        "20260904073335_BookingIsTheIcs",
        // The email outbox (ADR 0840): drops Notifications.EmailAttempts. The VALUES ARE NOT LOST — the same
        // migration creates EmailOutbox and backfills it from the pending notifications first, carrying each
        // notification's EmailAttempts into EmailOutbox.Attempts, so a notification three failures into its retry
        // budget keeps those three. The column goes because the count is bookkeeping about a delivery attempt
        // rather than a fact about the notification, and it is deleted with the queue row once the outcome is
        // known. Down() carries the counts back before dropping the table, so a rollback loses no more than the
        // forward migration did. The index dropped alongside it (EmailedAt, EmailFailedAt, Id) backed the old
        // pending predicate, which no longer exists.
        "20260927151156_AddEmailOutbox",
        // Retired Users columns (#2059, ADRs 1020/1021): drops WebDavPasswordHash, ImapPasswordHash and SmimeCertificatePem.
        // The VALUES ARE NOT LOST: the hashes were copied into ProtocolDevices by 20261031222421_ProtocolDevices, and the
        // certificates were carried into the registry by v0.56.0's startup. The migration REFUSES while any active user
        // holds a certificate that was neither carried nor answered with the retirement notification. Owner-approved
        // 2026-11-01.
        "20261101153713_DropRetiredUserColumns",
    };

    // Shape-breaking operations (ADR 1156): an AlterColumn, a rename — and their raw-SQL spellings — can break the
    // PREVIOUS version's pods, which keep serving beside the new ones through a rolling deployment (and beside the
    // pre-upgrade migration Job). They must be expand/contract: add the new shape, move the code, and contract only
    // in a LATER release. The migrations below predate the policy (all shipped before 2026-12-12); every NEW one is
    // a reviewed line saying which release expanded the shape and what this step contracts.
    private static readonly HashSet<string> ShapeBreakingAllowlist = new()
    {
        // Renames (corrected names shipped as renames, which a rolling window cannot survive — the old pods kept
        // reading the old name). Predate the policy.
        "20260712105112_AddMaskVersioning",
        "20260806100319_RenameDocumentCommentToChatMessage",
        "20260822104807_RenameCanManageIntrayesToIntrays",
        // AlterColumn (column definition changes): predate the policy.
        "20260712133511_AddDocumentAclInheritance",
        "20260712145645_AddDocumentVersionServiceAccountAuthor",
        "20260712160932_AddDocumentServiceAccountAuthor",
        "20260712165135_DocumentVersionStatusLifecycle",
        "20260712201321_RepositoryDocumentUnification",
        "20260714140459_AddDocumentVersionDocumentDate",
        "20260729115605_AllowPasskeyLoginDefaultOn",
        "20260807164245_ExternalLinksArePersonOnly",
        "20260809174845_DropContentsSortOrderStoreDefault",
        "20260916195714_DocumentMaskIsRequired",   // also alters via raw SQL
        "20261017063350_LicenceFreeModuleActivation",
        "20261019072911_PushTransportApns",
        // ADR 1231 slice 3 (source-exporter migration batches): EXPAND-ONLY, no contract. Relaxes NOT NULL on
        // OfflineSyncBatches.UserId/DeviceId and OfflineSyncItemResults.UserId so a source-exporter row can carry no
        // user/device; existing rows stay non-null, old pods keep inserting user batches with new columns ignored.
        // The partial unique index spelling replaces the old one; no data is dropped or rewritten.
        "20261222165049_AddSourceExporterMigrationBatches",
    };

    private static AlcifraDbContext MetadataContext() =>
        // A Npgsql context purely for migrations metadata — no connection is opened to read UpOperations.
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseNpgsql("Host=localhost;Database=metadata-only").Options,
            new CurrentTenantAccessor());

    [Fact]
    public void No_migration_drops_a_table_or_column_in_up_unless_allowlisted()
    {
        using var context = MetadataContext();
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.Database.ProviderName!;

        var violations = new List<string>();
        foreach (var (id, typeInfo) in assembly.Migrations)
        {
            if (DestructiveAllowlist.Contains(id))
            {
                continue;
            }

            var migration = assembly.CreateMigration(typeInfo, provider);
            var drops = migration.UpOperations
                .Where(IsDestructive)
                .Select(Describe)
                .ToList();
            if (drops.Count > 0)
            {
                violations.Add($"{id}: {string.Join(", ", drops)}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "Migrations must be data-preserving (ADR \"Data-preserving migrations\"). These drop a table/column in "
            + "Up() and are not allowlisted — reshape without data loss, or add to the allowlist with a reason:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    [Fact]
    public void The_allowlist_only_names_real_migrations()
    {
        using var context = MetadataContext();
        var ids = context.GetService<IMigrationsAssembly>().Migrations.Keys.ToHashSet();

        // A stale allowlist entry (typo / renamed migration) would silently weaken the guardrail.
        Assert.All(DestructiveAllowlist, id => Assert.Contains(id, ids));
        Assert.All(ShapeBreakingAllowlist, id => Assert.Contains(id, ids));
    }

    [Fact]
    public void No_migration_changes_shape_or_renames_in_up_unless_allowlisted()
    {
        using var context = MetadataContext();
        var assembly = context.GetService<IMigrationsAssembly>();
        var provider = context.Database.ProviderName!;

        var violations = new List<string>();
        foreach (var (id, typeInfo) in assembly.Migrations)
        {
            if (ShapeBreakingAllowlist.Contains(id))
            {
                continue;
            }

            var migration = assembly.CreateMigration(typeInfo, provider);
            var changes = migration.UpOperations
                .Where(IsShapeBreaking)
                .Select(DescribeShape)
                .ToList();
            if (changes.Count > 0)
            {
                violations.Add($"{id}: {string.Join(", ", changes)}");
            }
        }

        Assert.True(
            violations.Count == 0,
            "These migrations change a column or rename in Up() (ADR 1156). Old pods serve beside the new ones "
            + "through a rolling deployment, so the change must be expand/contract — add the new shape, move the "
            + "code, contract in a LATER release — or add the migration to the shape allowlist saying which release "
            + "expanded the shape and what this step contracts:"
            + Environment.NewLine + string.Join(Environment.NewLine, violations));
    }

    private static bool IsDestructive(MigrationOperation op) => op switch
    {
        DropColumnOperation or DropTableOperation => true,
        SqlOperation sql => DestructiveSqlVerbs.Any(
            verb => sql.Sql.Contains(verb, StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    private static string Describe(MigrationOperation op) => op switch
    {
        DropColumnOperation c => $"DropColumn {c.Table}.{c.Name}",
        DropTableOperation t => $"DropTable {t.Name}",
        SqlOperation sql => $"Sql {Condense(sql.Sql)}",
        _ => op.GetType().Name,
    };

    // Matched textually for the same reason as DestructiveSqlVerbs: an opaque SqlOperation must not walk around it.
    private static readonly string[] ShapeChangingSqlVerbs =
        ["RENAME COLUMN", "RENAME TO", "ALTER COLUMN", "SET DATA TYPE"];

    private static bool IsShapeBreaking(MigrationOperation op) => op switch
    {
        RenameTableOperation or RenameColumnOperation or AlterColumnOperation => true,
        SqlOperation sql => ShapeChangingSqlVerbs.Any(
            verb => sql.Sql.Contains(verb, StringComparison.OrdinalIgnoreCase)),
        _ => false,
    };

    private static string DescribeShape(MigrationOperation op) => op switch
    {
        RenameTableOperation t => $"RenameTable {t.Name} -> {t.NewName}",
        RenameColumnOperation c => $"RenameColumn {c.Table}.{c.Name} -> {c.NewName}",
        AlterColumnOperation c => $"AlterColumn {c.Table}.{c.Name}",
        SqlOperation sql => $"Sql {Condense(sql.Sql)}",
        _ => op.GetType().Name,
    };

    // Migration SQL is written as a formatted block; a violation message is more useful on one line.
    private static string Condense(string sql)
    {
        var oneLine = string.Join(' ', sql.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return oneLine.Length <= 120 ? oneLine : $"{oneLine[..120]}…";
    }
}
