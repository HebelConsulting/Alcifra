using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Api.Documents;
using Alcifra.Api.PasswordStores;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Localization;

namespace Alcifra.IntegrationTests;

// The listing projection publishes each provisioned personal-space item's stable personalKind (ADR 1266, #2012),
// computed from server-owned facts and never from the stored name. These pin the whole children projection against a
// real provisioned personal space, plus the rule's opposite: a user folder called "My Calendar" is nobody's kind.
public class PersonalKindProjectionTests
{
    private readonly Guid _tenantId = Guid.NewGuid();

    private AlcifraDbContext Ctx(SqliteConnection c, CurrentTenantAccessor a) =>
        new(new DbContextOptionsBuilder<AlcifraDbContext>().UseSqlite(c).Options, a);

    [Fact]
    public async Task Provisioned_personal_items_carry_their_kind_and_a_users_same_named_folder_does_not()
    {
        using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var accessor = new CurrentTenantAccessor { TenantId = _tenantId };
        using (var setup = Ctx(connection, accessor)) await setup.Database.EnsureCreatedAsync();

        Guid userId;
        using (var db = Ctx(connection, accessor))
        {
            db.Tenants.Add(new Tenant { Id = _tenantId, Name = "T", CreatedAt = DateTimeOffset.UtcNow });
            var user = new User { Id = Guid.NewGuid(), TenantId = _tenantId, Email = "u@t.test", DisplayName = "U", CreatedAt = DateTimeOffset.UtcNow };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            userId = user.Id;
            await new WellKnownMaskSeeder(db, NullLogger<WellKnownMaskSeeder>.Instance).EnsureWellKnownMasksAsync(_tenantId);
        }

        Guid rootId;
        Guid mailboxId;
        using (var db = Ctx(connection, accessor))
        {
            var spaces = new PersonalRepositoryProvisioner(db, NoOpAuditRecorder.Instance);
            var root = await spaces.EnsureAsync(userId, _tenantId, CancellationToken.None);
            rootId = root.Id;
            var mailbox = await new PersonalMailboxProvisioner(db, spaces).EnsureMailboxAsync(_tenantId, userId, CancellationToken.None);
            mailboxId = mailbox.Id;
            await new PersonalMailboxProvisioner(db, spaces).EnsureNotebookAsync(_tenantId, userId, CancellationToken.None);
            await new MyPasswordsProvisioner(db, spaces, NoOpAuditRecorder.Instance, NullLogger<MyPasswordsProvisioner>.Instance)
                .EnsureAsync(userId, _tenantId, CancellationToken.None);
        }

        // A user's own folder inside My Documents, carrying the English text of a personal name.
        using (var db = Ctx(connection, accessor))
        {
            var myDocuments = await db.Documents.SingleAsync(d => d.ParentId == rootId && d.Name == PersonalFolders.MyDocuments);
            db.Documents.Add(new Document
            {
                Id = Guid.NewGuid(),
                TenantId = _tenantId,
                ParentId = myDocuments.Id,
                Name = "My Calendar",
                MaskVersionId = await FolderMask.CurrentVersionIdAsync(db, _tenantId, CancellationToken.None) ?? Guid.Empty,
                CreatedByUserId = userId,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using (var db = Ctx(connection, accessor))
        {
            var rootChildren = await DocumentSummaryQueries.CompleteAsync(
                db,
                await DocumentSummaryQueries.BaseRows(db, db.Documents.Where(d => d.ParentId == rootId)).ToListAsync(),
                CancellationToken.None);
            var byName = rootChildren.ToDictionary(r => r.Name, r => r.PersonalKind);

            Assert.Equal(PersonalKinds.MyDocuments, byName[PersonalFolders.MyDocuments]);
            Assert.Equal(PersonalKinds.MyCalendar, byName[PersonalFolders.MyCalendar]);
            Assert.Equal(PersonalKinds.MyAddressbook, byName[PersonalFolders.MyAddressbook]);
            Assert.Equal(PersonalKinds.MyMailbox, byName[PersonalFolders.MyMailbox]);
            Assert.Equal(PersonalKinds.MyPasswords, byName[PersonalFolders.MyPasswords]);

            var notebook = await DocumentSummaryQueries.CompleteAsync(
                db,
                await DocumentSummaryQueries.BaseRows(db, db.Documents.Where(d => d.ParentId == mailboxId)).ToListAsync(),
                CancellationToken.None);
            Assert.Equal(PersonalKinds.Notebook, notebook.Single(n => n.Name == PersonalRepositoryProvisioner.NotebookFolderName).PersonalKind);

            var myDocumentsId = await db.Documents.Where(d => d.ParentId == rootId && d.Name == PersonalFolders.MyDocuments)
                .Select(d => d.Id).SingleAsync();
            var inside = await DocumentSummaryQueries.CompleteAsync(
                db,
                await DocumentSummaryQueries.BaseRows(db, db.Documents.Where(d => d.ParentId == myDocumentsId)).ToListAsync(),
                CancellationToken.None);
            Assert.Null(inside.Single(n => n.Name == "My Calendar").PersonalKind);
        }
    }
}
