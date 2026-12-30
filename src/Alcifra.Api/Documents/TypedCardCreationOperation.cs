using System.Text;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>What one typed-card create produced: the document, its first confirmed version and its current token.</summary>
public sealed record TypedCardCreationResult(Guid DocumentId, Guid VersionId, string Name, Guid ConcurrencyToken);

/// <summary>
/// Creates a contact or an appointment from its structured card (core #631, mobile #532): composes the vCard/iCalendar
/// bytes through the same composer the editors use, files them as the first version through the shared finalizer, and
/// audits the creation — shared by the online create endpoints and offline write-back.
/// </summary>
public sealed class TypedCardCreationOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IObjectStorageClient storage,
    DocumentFinalizer finalizer,
    IContactCardComposer contacts,
    IAppointmentComposer appointments,
    IDavCollectionKindRegistry kinds,
    IAuditRecorder audit)
{
    public async Task<TypedCardCreationResult> CreateContactAsync(
        Guid folderId, DocumentContactCardController.ContactCardResource request, Guid? proposedId = null,
        AuditOfflineOrigin? origin = null, CancellationToken cancellationToken = default)
    {
        var folder = await RequireFolderAsync(folderId, [WellKnownMaskIds.Addressbook], cancellationToken);
        var blob = contacts.Merge(null, DocumentContactCardController.FromResource(request), Guid.NewGuid().ToString());
        var name = FirstNonEmpty(request.FormattedName, Join(request.GivenName, request.FamilyName), request.Organization)
            ?? "New contact";
        return await CreateAsync(folder, name, blob, ".vcf", "text/vcard", proposedId, origin, cancellationToken);
    }

    public async Task<TypedCardCreationResult> CreateAppointmentAsync(
        Guid folderId, DocumentAppointmentController.AppointmentResource request, Guid? proposedId = null,
        AuditOfflineOrigin? origin = null, CancellationToken cancellationToken = default)
    {
        var calendarFamily = kinds.All.Where(kind => kind.Extension == ".ics" && !kind.ReadOnly).Select(kind => kind.FolderMaskId).ToArray();
        var folder = await RequireFolderAsync(folderId, calendarFamily, cancellationToken);
        var blob = appointments.Merge(null, DocumentAppointmentController.FromResource(request), Guid.NewGuid().ToString());
        var name = FirstNonEmpty(request.Summary) ?? "New appointment";
        return await CreateAsync(folder, name, blob, ".ics", "text/calendar", proposedId, origin, cancellationToken);
    }

    private async Task<Document> RequireFolderAsync(Guid folderId, IReadOnlyList<Guid> maskIds, CancellationToken cancellationToken)
    {
        var folder = await dbContext.Documents.FirstOrDefaultAsync(d => d.Id == folderId, cancellationToken);
        if (folder?.MaskVersionId is not { } maskVersionId)
        {
            throw DocumentNotFoundException.NotFound();
        }

        var actual = await dbContext.MaskVersions
            .Where(v => v.Id == maskVersionId)
            .Select(v => (Guid?)v.MaskId)
            .SingleOrDefaultAsync(cancellationToken);
        if (actual is not { } maskId || !maskIds.Contains(maskId))
        {
            throw DocumentNotFoundException.NotFound();
        }

        if (!(await access.GetCallerRightsAsync(folderId, cancellationToken)).CanCreateSubItems)
        {
            throw new DocumentAccessDeniedException("create children in");
        }

        return folder;
    }

    private async Task<TypedCardCreationResult> CreateAsync(
        Document folder, string name, string blob, string extension, string contentType,
        Guid? proposedId, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();
        var now = DateTimeOffset.UtcNow;
        var versionId = Guid.NewGuid();
        var storageFolderId = Guid.NewGuid();
        var document = new Document
        {
            Id = proposedId is { } proposed && proposed != Guid.Empty ? proposed : Guid.NewGuid(),
            TenantId = folder.TenantId,
            ParentId = folder.Id,
            Name = await UniqueNameAsync(folder.Id, name, cancellationToken),
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = now,
            StorageFolderId = storageFolderId,
        };
        var owned = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var transaction = owned;

        dbContext.Documents.Add(document);
        await dbContext.SaveChangesAsync(cancellationToken);

        var objectKey = ObjectKeyBuilder.Build(folder.TenantId, now, storageFolderId, versionId, extension);
        await storage.PutObjectAsync(objectKey, new MemoryStream(Encoding.UTF8.GetBytes(blob)), contentType, cancellationToken);

        var version = new DocumentVersion
        {
            Id = versionId,
            DocumentId = document.Id,
            TenantId = folder.TenantId,
            Status = DocumentVersionStatus.Pending,
            ObjectKey = objectKey,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = now,
            DocumentDate = DateOnly.FromDateTime(now.UtcDateTime),
        };
        dbContext.DocumentVersions.Add(version);
        await dbContext.SaveChangesAsync(cancellationToken);
        await finalizer.FinalizeAsync(version, cancellationToken, duplicates: DuplicatePolicy.Exempt);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }

        await audit.RecordAsync(AuditActions.DocumentCreated, "Document", document.Id, document.Name,
            cancellationToken: cancellationToken, offlineOrigin: origin);
        var token = await dbContext.Documents.AsNoTracking().Where(d => d.Id == document.Id).Select(d => d.ConcurrencyToken).SingleAsync(cancellationToken);
        return new TypedCardCreationResult(document.Id, version.Id, document.Name, token);
    }

    private async Task<string> UniqueNameAsync(Guid folderId, string name, CancellationToken cancellationToken)
    {
        var taken = await dbContext.Documents.Where(d => d.ParentId == folderId).Select(d => d.Name).ToListAsync(cancellationToken);
        if (!taken.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return name;
        }

        for (var suffix = 2; ; suffix++)
        {
            var candidate = $"{name} ({suffix})";
            if (!taken.Contains(candidate, StringComparer.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }
    }

    private static string? FirstNonEmpty(params string?[] candidates) =>
        candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c))?.Trim();

    private static string? Join(string? given, string? family) =>
        string.Join(' ', new[] { given, family }.Where(p => !string.IsNullOrWhiteSpace(p))) is { Length: > 0 } joined
            ? joined
            : null;
}
