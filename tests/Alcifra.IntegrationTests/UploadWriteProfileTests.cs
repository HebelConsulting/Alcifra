using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Api.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.Tenants;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Audit;
using Alcifra.Infrastructure.Documents;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Infrastructure.Search;
using Alcifra.Infrastructure.Storage;
using Xunit.Abstractions;

namespace Alcifra.IntegrationTests;

// Command budget of the upload write path (#3110): PUT finalize is one of the three calls one native upload makes.
// The profile records where its commands go and pins the trimmed budget; the create operation's one-transaction
// shape, command budget and rollback live in DocumentSummaryRowBuildCostTests.
public sealed class UploadWriteProfileTests(ITestOutputHelper output)
{
    private sealed class StubWormLock : IWormLockService
    {
        public Task ReconcileAsync(Guid documentId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class StubQuota : IStorageQuotaService
    {
        public Task<bool> CanStoreAsync(Guid tenantId, long additionalBytes, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);

        public Task AdjustUsageAsync(Guid tenantId, long deltaBytes, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class RecordingCommands : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        {
            Record(command);
            return base.ReaderExecuted(command, eventData, result);
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
        {
            Record(command);
            return base.ScalarExecuted(command, eventData, result);
        }

        public override ValueTask<object?> ScalarExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ScalarExecutedAsync(command, eventData, result, cancellationToken);
        }

        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        {
            Record(command);
            return base.NonQueryExecuted(command, eventData, result);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command) =>
            Commands.Add(string.Join(' ', command.CommandText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
    }

    private sealed record Fixture(SqliteConnection Connection, DbContextOptions<AlcifraDbContext> Options,
        RecordingCommands Commands, Guid TenantId, Guid UserId, Guid FolderId, Guid DocumentId, Guid VersionId,
        string ObjectKey, InMemoryObjectStorage Storage) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Connection.DisposeAsync();
    }

    private static async Task<Fixture> SeedFinalizeAsync()
    {
        var connection = new SqliteConnection("Filename=:memory:");
        await connection.OpenAsync();
        var commands = new RecordingCommands();
        var options = new DbContextOptionsBuilder<AlcifraDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(
                new DatabaseCommandTimingInterceptor(
                    new DatabaseTimingOptions(TimeSpan.MaxValue, TimeSpan.MaxValue), NullLogger.Instance),
                commands)
            .Options;
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var folderId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var versionId = Guid.NewGuid();
        var objectKey = $"tenants/{tenantId}/2026/{Guid.NewGuid():N}/content.txt";
        var storage = new InMemoryObjectStorage();
        storage.Objects[objectKey] = System.Text.Encoding.UTF8.GetBytes("upload profile body");

        var tenantAccessor = new CurrentTenantAccessor { TenantId = tenantId };
        using (var setup = new AlcifraDbContext(options, tenantAccessor))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        using (var seed = new AlcifraDbContext(options, tenantAccessor, lookupCache: new RequestLookupCache()))
        {
            seed.Tenants.Add(new Tenant { Id = tenantId, Name = "Upload Profile", CreatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
            await new WellKnownMaskSeeder(seed, NullLogger<WellKnownMaskSeeder>.Instance).EnsureWellKnownMasksAsync(tenantId);
            var folderMaskVersionId = await seed.MaskVersions
                .Where(v => v.MaskId == WellKnownMaskIds.Folder && v.IsCurrent).Select(v => v.Id).SingleAsync();
            seed.Users.Add(new User
            {
                Id = userId,
                TenantId = tenantId,
                Email = "profile@example.test",
                DisplayName = "Profile User",
                IsActive = true,
                ClearanceRank = 10,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            seed.Documents.AddRange(
                new Document
                {
                    Id = folderId,
                    TenantId = tenantId,
                    Name = "Folder",
                    MaskVersionId = folderMaskVersionId,
                    CreatedByUserId = userId,
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new Document
                {
                    Id = documentId,
                    TenantId = tenantId,
                    ParentId = folderId,
                    Name = "profile",
                    MaskVersionId = folderMaskVersionId,
                    CreatedByUserId = userId,
                    CreatedAt = DateTimeOffset.UtcNow
                });
            seed.DocumentVersions.Add(new DocumentVersion
            {
                Id = versionId,
                TenantId = tenantId,
                DocumentId = documentId,
                Status = DocumentVersionStatus.Pending,
                ObjectKey = objectKey,
                CreatedByUserId = userId,
                CreatedAt = DateTimeOffset.UtcNow,
                DocumentDate = DateOnly.FromDateTime(DateTime.UtcNow),
            });
            await seed.SaveChangesAsync();
        }

        return new Fixture(connection, options, commands, tenantId, userId, folderId, documentId, versionId, objectKey, storage);
    }

    [Fact]
    public async Task Finalize_command_profile_is_measured_and_bounded()
    {
        await using var fixture = await SeedFinalizeAsync();
        var tenant = new CurrentTenantAccessor { TenantId = fixture.TenantId };
        await using var db = new AlcifraDbContext(fixture.Options, tenant, lookupCache: new RequestLookupCache());
        var version = await db.DocumentVersions.SingleAsync(v => v.Id == fixture.VersionId);
        var finalizer = new DocumentFinalizer(
            db, fixture.Storage, null!, null!, new SearchIndexOutboxQueue(db, tenant),
            NoOpSearchablePdfQueue.Instance, new StubWormLock(), new StubQuota(),
            new ChatSystemEntryRecorder(db, TimeProvider.System), null!, null!,
            new MaskContainmentProvider(), NoOpAuditRecorder.Instance, new DavCollectionKindRegistry([]),
            NullLogger<DocumentFinalizer>.Instance);

        fixture.Commands.Commands.Clear();
        using var trace = RequestPhaseTrace.BeginScope();
        await finalizer.FileAsync(version, CancellationToken.None);

        var total = fixture.Commands.Commands.Count;
        output.WriteLine($"finalize FileAsync (SQLite): {total} DbCommands, trace={trace.Trace.DbCommands}");
        foreach (var group in fixture.Commands.Commands
                     .Select(c => Normalize(c))
                     .GroupBy(c => c)
                     .OrderByDescending(g => g.Count()))
        {
            output.WriteLine($"{group.Count(),3} x {group.Key}");
        }

        Assert.Equal(DocumentVersionStatus.Confirmed, version.Status);
        Assert.True(total <= 20, $"finalize FileAsync: {total} DbCommands");
    }

    private static string Normalize(string command)
    {
        var first = command.Split(' ', 3);
        var verb = first.Length switch { >= 2 => $"{first[0]} {first[1]}", 1 => first[0], _ => command };
        var table = System.Text.RegularExpressions.Regex.Match(command, "(?:FROM|INTO|UPDATE|JOIN) \"([A-Za-z_]+)\"") is { Success: true } m
            ? m.Groups[1].Value
            : string.Empty;
        return table.Length > 0 ? $"{verb} {table}" : verb;
    }
}
