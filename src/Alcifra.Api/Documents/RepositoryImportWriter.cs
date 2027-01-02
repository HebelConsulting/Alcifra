using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Import;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>Where one imported document goes: a normal parent folder, or an existing document it maps onto
/// (a personal space root, mailbox or notebook).</summary>
internal sealed record DocumentPlacement(Guid? ParentId, Guid? ExistingDocumentId, bool Relocated);

/// <summary>
/// The entity-writing domain logic of a repository import (ADR 0527), shared by the archive importer and the
/// granular source-exporter migration operations (ADR 1231, slice 3): creating a document row, placing it in a
/// personal space, applying its mask/index data, filing a version and adding comments, annotations, references
/// and ACL grants. Neither caller has a second implementation of these rules.
/// </summary>
public sealed class RepositoryImportWriter(
    AlcifraDbContext dbContext,
    IObjectStorageClient objectStorage,
    IStorageQuotaService storageQuota,
    IDocumentIndexQueue indexQueue,
    ISearchablePdfQueue searchablePdfQueue,
    PersonalRepositoryProvisioner personalRepositories,
    PersonalMailboxProvisioner personalMailboxes)
{
    private static readonly HashSet<string> SearchablePdfSourceExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".tif", ".tiff", ".pdf" };

    private readonly List<SearchablePdfJob> _searchablePdfJobs = [];

    public long ImportedBytes { get; private set; }

    public async Task<string> UniqueChildNameAsync(Guid? parentId, string desired, CancellationToken cancellationToken)
    {
        var siblings = await dbContext.Documents.Where(d => d.ParentId == parentId).Select(d => d.Name).ToListAsync(cancellationToken);
        // Siblings created earlier in THIS round are not in the database yet; including them keeps two same-named
        // roots of a multi-root archive (or any same-round siblings) from colliding at SaveChanges (#3155).
        siblings.AddRange(dbContext.Documents.Local
            .Where(d => d.ParentId == parentId && dbContext.Entry(d).State == EntityState.Added)
            .Select(d => d.Name));
        return UniqueName(desired, siblings);
    }

    internal static string UniqueName(string desired, ICollection<string> taken)
    {
        if (!taken.Contains(desired))
        {
            return desired;
        }

        var candidate = $"{desired} (imported)";
        var n = 2;
        while (taken.Contains(candidate))
        {
            candidate = $"{desired} (imported {n++})";
        }

        return candidate;
    }

    public async Task<Guid> MyDocumentsIdAsync(Guid personalRootId, CancellationToken cancellationToken) =>
        await dbContext.Documents
            .Where(d => d.ParentId == personalRootId && d.Name == PersonalFolders.MyDocuments)
            .Select(d => d.Id)
            .FirstOrDefaultAsync(cancellationToken) is { } id && id != Guid.Empty
            ? id
            : throw new InvalidOperationException(
                $"The personal space {personalRootId} has no '{PersonalFolders.MyDocuments}' folder to file an "
                + "inadmissible imported document into (#630).");

    public async Task<Guid> EnsurePersonalSpaceAsync(Guid ownerUserId, Guid tenantId, Guid? maskVersionId, CancellationToken cancellationToken)
    {
        var personal = await personalRepositories.EnsureAsync(ownerUserId, tenantId, cancellationToken);
        if (maskVersionId is { } mappedMaskVersionId)
        {
            personal.MaskVersionId = mappedMaskVersionId;
        }

        return personal.Id;
    }

    internal async Task<DocumentPlacement> ResolvePlacementAsync(
        ArchiveDocument doc, Guid? parentTargetId, Guid tenantId, Guid? personalOwnerUserId,
        Guid? archivedMaskId, CancellationToken cancellationToken)
    {
        if (personalOwnerUserId is { } ownerUserId)
        {
            var personalId = await EnsurePersonalSpaceAsync(ownerUserId, tenantId, null, cancellationToken);
            return new DocumentPlacement(null, personalId, Relocated: false);
        }

        if (parentTargetId is not { } parentId)
        {
            return new DocumentPlacement(null, null, Relocated: false);
        }

        var local = dbContext.Documents.Local.FirstOrDefault(d => d.Id == parentId);
        Guid? personalRootOwnerId = local is not null
            ? local.PersonalRootOwnerId
            : await dbContext.Documents.Where(d => d.Id == parentId).Select(d => d.PersonalRootOwnerId).FirstOrDefaultAsync(cancellationToken);
        if (personalRootOwnerId is { } spaceOwnerId)
        {
            if (archivedMaskId == WellKnownMaskIds.Mailbox)
            {
                var mailbox = await personalMailboxes.EnsureMailboxAsync(tenantId, spaceOwnerId, cancellationToken);
                return new DocumentPlacement(null, mailbox.Id, Relocated: true);
            }

            if (archivedMaskId == WellKnownMaskIds.Notebook)
            {
                return new DocumentPlacement(
                    null, await personalMailboxes.EnsureNotebookAsync(tenantId, spaceOwnerId, cancellationToken), Relocated: true);
            }

            if (archivedMaskId is { } maskId && !PersonalFolders.FirstLevelMasks.Contains(maskId))
            {
                return new DocumentPlacement(
                    await MyDocumentsIdAsync(parentId, cancellationToken), null, Relocated: true);
            }
        }

        return new DocumentPlacement(parentId, null, Relocated: false);
    }

    internal Guid CreateDocument(
        ArchiveDocument doc, Guid tenantId, Guid? parentId, string name, Guid? createdByUserId, Guid? createdByServiceAccountId, Guid originTenantId)
    {
        var newId = Guid.NewGuid();
        dbContext.Documents.Add(new Document
        {
            Id = newId,
            TenantId = tenantId,
            ParentId = parentId,
            Name = name,
            MaskVersionId = Guid.Empty, // set in FinalizeDocumentAsync
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = doc.CreatedAt,
            BreaksInheritance = doc.BreaksInheritance,
            OriginTenantId = originTenantId,
            OriginDocumentId = doc.Id,
        });
        return newId;
    }

    internal void AddFieldValues(Guid documentId, IEnumerable<ArchiveIndexValue> values, IReadOnlyDictionary<Guid, Guid> fieldDefMap, Guid tenantId)
    {
        foreach (var value in values)
        {
            if (fieldDefMap.TryGetValue(value.FieldDefinitionId, out var targetFieldId))
            {
                dbContext.FieldValues.Add(new FieldValue
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    DocumentId = documentId,
                    FieldDefinitionId = targetFieldId,
                    Value = value.Value,
                    Ordinal = value.Ordinal,
                });
            }
        }
    }

    public async Task FinalizeDocumentAsync(
        Guid documentId, Guid? mappedMaskVersionId, Guid? archivedMaskId, string? sensitivityLabel,
        IReadOnlyDictionary<string, Guid>? labelMap, CancellationToken cancellationToken)
    {
        var entity = await dbContext.Documents.SingleAsync(d => d.Id == documentId, cancellationToken);

        // A CORE-OWNED mask (the manuals folder's, ADR 0891) is not the archive's to give: only the core assigns
        // it, and there is one such folder per tenant. A newly imported document loses it (Guid.Empty); one that
        // already wore it keeps it untouched rather than being refused for "removing" it.
        if (archivedMaskId is { } archivedCoreMask && WellKnownMaskIds.CoreOwnedMasks.Contains(archivedCoreMask))
        {
            var alreadyWore = dbContext.Entry(entity).State != EntityState.Added
                && await dbContext.MaskVersions.AnyAsync(v => v.Id == entity.MaskVersionId && v.MaskId == archivedCoreMask, cancellationToken);
            if (!alreadyWore)
            {
                entity.MaskVersionId = Guid.Empty;
            }
        }
        else
        {
            entity.MaskVersionId = mappedMaskVersionId ?? Guid.Empty;
        }

        Guid? labelId = null;
        if (sensitivityLabel is { Length: > 0 } labelName)
        {
            labelId = labelMap is not null
                ? (labelMap.TryGetValue(labelName, out var id) ? id : null)
                : await dbContext.SensitivityLabelDefinitions
                    .Where(l => l.Name == labelName).Select(l => (Guid?)l.Id).FirstOrDefaultAsync(cancellationToken);
        }

        entity.SensitivityLabelId = labelId;
    }

    internal async Task<(Guid VersionId, long Size)> AddVersionFromStreamAsync(
        ArchiveVersion version, Guid documentId, Guid tenantId, Stream content,
        Guid? createdByUserId, Guid? createdByServiceAccountId, int? versionNumberOverride,
        CancellationToken cancellationToken, Guid? proposedVersionId = null)
    {
        await using var spool = new FileStream(
            Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long size = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await spool.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            sha.AppendData(buffer, 0, read);
            size += read;
        }

        var computed = Convert.ToHexString(sha.GetHashAndReset());
        if (version.BlobRef is { Length: > 0 } blobRef && !string.Equals(computed, blobRef, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(computed, version.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArchiveBlobCorruptException();
        }

        if (version.BlobRef is not { Length: > 0 } && version.Sha256 is { Length: > 0 } sha256
            && !string.Equals(computed, sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArchiveBlobCorruptException();
        }

        var (versionId, objectKey) = await CreateVersionRowAsync(
            version, documentId, tenantId, createdByUserId, createdByServiceAccountId, versionNumberOverride, size,
            proposedVersionId, cancellationToken);
        spool.Position = 0;
        await objectStorage.PutObjectAsync(objectKey, spool, "application/octet-stream", cancellationToken);
        ImportedBytes += size;
        await AdjustQuotaAsync(tenantId, cancellationToken);
        return (versionId, size);
    }

    internal async Task<(Guid VersionId, long Size)> AddVersionFromStagedAsync(
        ArchiveVersion version, Guid documentId, Guid tenantId, string stagingKey,
        Guid? createdByUserId, Guid? createdByServiceAccountId, int? versionNumberOverride,
        CancellationToken cancellationToken, Guid? proposedVersionId = null)
    {
        var sizeBytes = await objectStorage.GetObjectSizeAsync(stagingKey, cancellationToken);
        var (versionId, objectKey) = await CreateVersionRowAsync(
            version, documentId, tenantId, createdByUserId, createdByServiceAccountId, versionNumberOverride,
            sizeBytes, proposedVersionId, cancellationToken);
        await objectStorage.CopyObjectAsync(stagingKey, objectKey, cancellationToken);
        ImportedBytes += sizeBytes;
        await AdjustQuotaAsync(tenantId, cancellationToken);
        return (versionId, sizeBytes);
    }

    private async Task<(Guid VersionId, string ObjectKey)> CreateVersionRowAsync(
        ArchiveVersion version, Guid documentId, Guid tenantId, Guid? createdByUserId, Guid? createdByServiceAccountId,
        int? versionNumberOverride, long sizeBytes, Guid? proposedVersionId, CancellationToken cancellationToken)
    {
        var versionId = proposedVersionId is { } proposed && proposed != Guid.Empty
            ? proposed
            : Guid.NewGuid();
        var storageFolderId = dbContext.Documents.Local.FirstOrDefault(d => d.Id == documentId)?.StorageFolderId
            ?? await dbContext.Documents.Where(d => d.Id == documentId).Select(d => d.StorageFolderId).FirstAsync(cancellationToken);
        var objectKey = ObjectKeyBuilder.Build(tenantId, version.FiledAt, storageFolderId, versionId, version.FileExtension);

        dbContext.DocumentVersions.Add(new DocumentVersion
        {
            Id = versionId,
            TenantId = tenantId,
            DocumentId = documentId,
            Status = DocumentVersionStatus.Confirmed,
            VersionNumber = versionNumberOverride ?? version.VersionNumber,
            Sha256Hash = version.Sha256,
            ObjectKey = objectKey,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = version.FiledAt,
            DocumentDate = DateOnly.ParseExact(version.DocumentDate, "yyyy-MM-dd"),
            DocumentTime = version.DocumentTime is { } t
                && TimeOnly.TryParse(t, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dtime)
                    ? dtime
                    : null,
            OcrLanguages = version.OcrLanguages,
            Comment = version.Comment,
            SizeBytes = sizeBytes,
        });

        if (SearchablePdfSourceExtensions.Contains(Path.GetExtension(objectKey)))
        {
            _searchablePdfJobs.Add(new SearchablePdfJob(tenantId, documentId, versionId));
        }

        return (versionId, objectKey);
    }

    internal Guid AddChatMessage(
        ArchiveChatMessage message, Guid documentId, Guid? parentMessageId, Guid tenantId,
        Guid? createdByUserId, Guid? createdByServiceAccountId, Func<Guid, Guid?>? mentionUserLookup = null)
    {
        var newId = Guid.NewGuid();
        var body = mentionUserLookup is null
            ? message.Body
            : ChatMentions.Remap(message.Body, mentionUserLookup);

        dbContext.ChatMessages.Add(new ChatMessage
        {
            Id = newId,
            TenantId = tenantId,
            DocumentId = documentId,
            ParentMessageId = parentMessageId,
            Body = body,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = message.CreatedAt,
        });

        if (mentionUserLookup is not null)
        {
            var mappedMentions = ChatMentions.Parse(message.Body)
                .Select(mentionUserLookup)
                .OfType<Guid>()
                .Distinct();
            foreach (var mentionedId in mappedMentions)
            {
                dbContext.ChatMessageMentions.Add(new ChatMessageMention
                {
                    Id = Guid.NewGuid(),
                    TenantId = tenantId,
                    ChatMessageId = newId,
                    UserId = mentionedId,
                    CreatedAt = message.CreatedAt,
                });
            }
        }

        return newId;
    }

    internal Guid AddAnnotation(
        ArchiveAnnotation annotation, Guid documentId, Guid documentVersionId, Guid tenantId,
        Guid? createdByUserId, Guid? createdByServiceAccountId)
    {
        var newId = Guid.NewGuid();
        dbContext.DocumentAnnotations.Add(new DocumentAnnotation
        {
            Id = newId,
            TenantId = tenantId,
            DocumentId = documentId,
            DocumentVersionId = documentVersionId,
            PageIndex = annotation.PageIndex,
            Kind = (AnnotationKind)annotation.Kind,
            PositionX = annotation.PositionX,
            PositionY = annotation.PositionY,
            Width = annotation.Width,
            Height = annotation.Height,
            Points = annotation.Points,
            Text = annotation.Text,
            Color = annotation.Color,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = annotation.CreatedAt,
            UpdatedAt = annotation.CreatedAt,
        });
        return newId;
    }

    internal Guid AddReference(
        ArchiveReference reference, Guid parentFolderId, Guid targetDocumentId, Guid tenantId,
        Guid? createdByUserId, Guid? createdByServiceAccountId)
    {
        var newId = Guid.NewGuid();
        dbContext.DocumentReferences.Add(new DocumentReference
        {
            Id = newId,
            TenantId = tenantId,
            ParentFolderId = parentFolderId,
            TargetDocumentId = targetDocumentId,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = reference.CreatedAt,
        });
        return newId;
    }

    internal async Task AddAclEntryAsync(
        Guid documentId, ArchiveAcl acl, Guid tenantId, Guid? userId, Guid? groupId, Guid? serviceAccountId,
        CancellationToken cancellationToken)
    {
        if (userId is null && serviceAccountId is null && groupId is null)
        {
            return;
        }

        // A document mapped onto an EXISTING one already carries grants — a personal repository is created
        // with its owner's (ADR 0370/0587), so importing the archive's grant for that same user hits the
        // partial unique index and fails the whole import. The existing grant wins.
        if (await dbContext.AclEntries.AnyAsync(a => a.DocumentId == documentId
                && a.UserId == userId && a.ServiceAccountId == serviceAccountId && a.GroupId == groupId, cancellationToken))
        {
            return;
        }

        dbContext.AclEntries.Add(new AclEntry
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            DocumentId = documentId,
            UserId = userId,
            GroupId = groupId,
            ServiceAccountId = serviceAccountId,
            CanSee = acl.CanSee,
            CanReadContent = acl.CanReadContent,
            CanEditContent = acl.CanEditContent,
            CanEditIndexData = acl.CanEditIndexData,
            CanDelete = acl.CanDelete,
            CanCreateSubItems = acl.CanCreateSubItems,
            CanMove = acl.CanMove,
            CanManagePermissions = acl.CanManagePermissions,
            CanAnnotate = acl.CanAnnotate,
            CreatedAt = DateTimeOffset.UtcNow,
        });
    }

    public async Task AddGroupMembershipAsync(Guid groupId, Guid userId, Guid tenantId, CancellationToken cancellationToken)
    {
        if (!await dbContext.GroupMemberships.AnyAsync(x => x.GroupId == groupId && x.UserId == userId, cancellationToken))
        {
            dbContext.GroupMemberships.Add(new GroupMembership { TenantId = tenantId, GroupId = groupId, UserId = userId });
        }
    }

    public Task EnqueueIndexAsync(IReadOnlyList<Guid> documentIds, CancellationToken cancellationToken) =>
        indexQueue.EnqueueManyAsync(documentIds, cancellationToken);

    public async Task FlushSearchableJobsAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (_searchablePdfJobs.Count == 0)
        {
            return;
        }

        var exempt = await OcrExemption.ExemptDocumentIdsAsync(
            dbContext, [.. _searchablePdfJobs.Select(j => j.DocumentId).Distinct()], cancellationToken);
        await searchablePdfQueue.EnqueueManyAsync(
            [.. _searchablePdfJobs.Where(j => !exempt.Contains(j.DocumentId))], cancellationToken);
        _searchablePdfJobs.Clear();
    }

    public async Task AdjustQuotaAsync(Guid tenantId, CancellationToken cancellationToken)
    {
        if (ImportedBytes > 0)
        {
            await storageQuota.AdjustUsageAsync(tenantId, ImportedBytes, cancellationToken);
            ImportedBytes = 0;
        }
    }
}
