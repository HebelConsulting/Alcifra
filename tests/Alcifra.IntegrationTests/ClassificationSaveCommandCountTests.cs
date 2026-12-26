using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;
using Xunit.Abstractions;

namespace Alcifra.IntegrationTests;

// classify-save is the SaveChanges that assigns a document's type during finalization (#3034). On 2026-12-26 it
// issued 23 database commands inside a slow finalize; the same mask reassignment here issued 19. Mask facts are
// now fetched once per save through MaskLookup (the lookup cache is cleared after every SaveChanges) instead of
// once per invariant, bringing this save to 11. The ceiling is a ratchet against creeping back to one query per
// invariant — raise it only with a reason and a measured command count.
public sealed class ClassificationSaveCommandCountTests(ITestOutputHelper output)
{
    private readonly Guid _tenantId = Guid.NewGuid();

    private DbContextOptions<AlcifraDbContext> OptionsFor(SqliteConnection connection) =>
        new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(new DatabaseCommandTimingInterceptor(
                new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue), NullLogger.Instance))
            .Options;

    private AlcifraDbContext Context(DbContextOptions<AlcifraDbContext> options) =>
        new(options, new CurrentTenantAccessor { TenantId = _tenantId });

    [Fact]
    public async Task Mask_reassignment_save_stays_within_its_command_ceiling()
    {
        await using var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var options = OptionsFor(connection);

        Guid documentId;
        using (var setup = Context(options))
        {
            await setup.Database.EnsureCreatedAsync();
            setup.Tenants.Add(new Tenant { Id = _tenantId, Name = "Command Count", CreatedAt = DateTimeOffset.UtcNow });
            var user = new User { Id = Guid.NewGuid(), TenantId = _tenantId, Email = "u@t.test", DisplayName = "U", CreatedAt = DateTimeOffset.UtcNow };
            setup.Users.Add(user);
            await setup.SaveChangesAsync();
            await new WellKnownMaskSeeder(setup, NullLogger<WellKnownMaskSeeder>.Instance).EnsureWellKnownMasksAsync(_tenantId);

            var folder = new Document { Id = Guid.NewGuid(), TenantId = _tenantId, Name = "Bench", CreatedByUserId = user.Id, CreatedAt = DateTimeOffset.UtcNow };
            var document = new Document
            {
                Id = documentId = Guid.NewGuid(),
                TenantId = _tenantId,
                ParentId = folder.Id,
                Name = "load",
                CreatedByUserId = user.Id,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            setup.Documents.AddRange(folder, document);
            await setup.SaveChangesAsync();
        }

        using (var db = Context(options))
        {
            var basicEntryVersionId = await db.MaskVersions
                .Where(v => v.MaskId == WellKnownMaskIds.BasicEntry && v.IsCurrent)
                .Select(v => v.Id)
                .SingleAsync();

            using var trace = RequestPhaseTrace.BeginScope();
            var document = await db.Documents.SingleAsync(d => d.Id == documentId);
            var before = trace.Trace.DbCommands;
            document.MaskVersionId = basicEntryVersionId;
            await db.SaveChangesAsync();
            var commands = trace.Trace.DbCommands - before;

            output.WriteLine($"mask reassignment save: {commands} DbCommands");
            Assert.InRange(commands, 1, 11);
            Assert.Equal(basicEntryVersionId, await db.Documents.Where(d => d.Id == documentId).Select(d => d.MaskVersionId).SingleAsync());
        }
    }
}
