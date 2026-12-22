using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors.Exceptions.Migration;
using Alcifra.ApiClient.Offline;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Domain.SourceExporters;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.OfflineSync;

/// <summary>One target document's server-side base state, returned for lost-checkpoint recovery (ADR 1242, slice 4).</summary>
public sealed class TargetDocumentStateResource
{
    public Guid SourceId { get; set; }
    public Guid DocumentId { get; set; }
    public Guid? ParentDocumentId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsFolder { get; set; }
    public string? MaskName { get; set; }
    public Guid? MaskId { get; set; }
    public Guid? MaskVersionId { get; set; }
    public string? SensitivityLabel { get; set; }
    public bool BreaksInheritance { get; set; }
    public string Etag { get; set; } = string.Empty;
    public Guid? CurrentVersionId { get; set; }
    public string? CurrentVersionSha256 { get; set; }
    public List<TargetVersionStateResource> Versions { get; set; } = [];
    public List<TargetFieldFingerprintResource> IndexFingerprints { get; set; } = [];
    public string AclFingerprint { get; set; } = string.Empty;
    public List<TargetAnnotationStateResource> Annotations { get; set; } = [];
    public List<TargetCommentStateResource> Comments { get; set; } = [];
    public List<TargetReferenceStateResource> References { get; set; } = [];
    public List<string> Tags { get; set; } = [];
}

public sealed class TargetVersionStateResource
{
    public Guid Id { get; set; }
    public int? VersionNumber { get; set; }
    public string Sha256 { get; set; } = string.Empty;
    public DateTimeOffset FiledAt { get; set; }
    public string FileExtension { get; set; } = string.Empty;
    public string? Comment { get; set; }
    public string? DocumentDate { get; set; }
    public string? DocumentTime { get; set; }
    public string? OcrLanguages { get; set; }
}

public sealed class TargetFieldFingerprintResource
{
    public Guid FieldDefinitionId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
}

public sealed class TargetAnnotationStateResource
{
    public Guid Id { get; set; }
    public Guid DocumentVersionId { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
}

public sealed class TargetCommentStateResource
{
    public Guid Id { get; set; }
    public Guid? ParentMessageId { get; set; }
    public string BodyFingerprint { get; set; } = string.Empty;
}

public sealed class TargetReferenceStateResource
{
    public Guid Id { get; set; }
    public Guid ParentFolderId { get; set; }
    public Guid TargetDocumentId { get; set; }
}

public sealed class TargetMaskStateResource
{
    public Guid SourceMaskId { get; set; }
    public Guid SourceMaskVersionId { get; set; }
    public Guid TargetMaskId { get; set; }
    public Guid TargetMaskVersionId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public List<TargetMaskFieldStateResource> Fields { get; set; } = [];
}

public sealed class TargetMaskFieldStateResource
{
    public Guid SourceFieldId { get; set; }
    public Guid TargetFieldId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int DataType { get; set; }
    public bool IsRequired { get; set; }
    public bool IsList { get; set; }
    public string? FormatPattern { get; set; }
    public int? MaxTextLength { get; set; }
    public string? MinValue { get; set; }
    public string? MaxValue { get; set; }
}

public sealed class TargetEntityLinkStateResource
{
    public int Kind { get; set; }
    public Guid SourceEntityId { get; set; }
    public Guid TargetEntityId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? Fingerprint { get; set; }
    public bool IsGroup { get; set; }
}

public sealed class SourceExporterTargetStateResource
{
    public Guid TargetId { get; set; }
    public Guid SourceExporterId { get; set; }
    public Guid SourceArchiveId { get; set; }
    public Guid TargetRootDocumentId { get; set; }
    public List<TargetDocumentStateResource> Documents { get; set; } = [];
    public List<TargetMaskStateResource> Masks { get; set; } = [];
    public List<TargetEntityLinkStateResource> Links { get; set; } = [];
}

/// <summary>
/// Projects the current server state of a registered migration target for lost-checkpoint reconciliation (ADR 1242,
/// slice 4): every target document with its origin key and base fingerprints, the owned structural entity links and
/// masks. Read-only and scoped to the calling exporter; the exporter compares its source against this base.
/// </summary>
public sealed class SourceExporterTargetStateService(AlcifraDbContext dbContext)
{
    public async Task<SourceExporterTargetStateResource> GetAsync(
        Guid targetId, Guid tenantId, Guid serviceAccountId, CancellationToken cancellationToken)
    {
        var target = await dbContext.SourceExporterTargets.AsNoTracking()
            .SingleOrDefaultAsync(t => t.Id == targetId && t.TenantId == tenantId, cancellationToken)
            ?? throw new MigrationTargetInvalidException($"Registered exporter target {targetId} does not exist.");
        var bound = await dbContext.SourceExporters.AsNoTracking()
            .Where(e => e.Id == target.SourceExporterId && e.TenantId == tenantId
                && dbContext.ServiceAccounts.Any(s => s.Id == serviceAccountId && s.Id == e.ServiceAccountId))
            .AnyAsync(cancellationToken);
        if (!bound)
        {
            throw new MigrationExporterRefusedException("This exporter service account does not own the target.");
        }

        var subtree = await SubtreeIdsAsync(target.TargetRootDocumentId, cancellationToken);
        var documents = await dbContext.Documents.AsNoTracking()
            .Where(d => subtree.Contains(d.Id) && d.OriginTenantId == target.SourceArchiveId && d.OriginDocumentId != null)
            .ToListAsync(cancellationToken);
        var docIds = documents.Select(d => d.Id).ToList();
        var versions = await dbContext.DocumentVersions.AsNoTracking()
            .Where(v => docIds.Contains(v.DocumentId) && v.Status == DocumentVersionStatus.Confirmed)
            .OrderBy(v => v.VersionNumber).ToListAsync(cancellationToken);
        var versionsByDoc = versions.GroupBy(v => v.DocumentId).ToDictionary(g => g.Key, g => g.ToList());
        var fieldValues = await dbContext.FieldValues.AsNoTracking()
            .Where(v => docIds.Contains(v.DocumentId)).ToListAsync(cancellationToken);
        var valuesByDoc = fieldValues.GroupBy(v => v.DocumentId).ToDictionary(g => g.Key, g => g.ToList());
        var aclRows = await dbContext.AclEntries.AsNoTracking()
            .Where(a => docIds.Contains(a.DocumentId)).ToListAsync(cancellationToken);
        var aclByDoc = aclRows.GroupBy(a => a.DocumentId).ToDictionary(g => g.Key, g => g.ToList());
        var annotations = await dbContext.DocumentAnnotations.AsNoTracking()
            .Where(a => docIds.Contains(a.DocumentId)).ToListAsync(cancellationToken);
        var annotationsByDoc = annotations.GroupBy(a => a.DocumentId).ToDictionary(g => g.Key, g => g.ToList());
        var comments = await dbContext.ChatMessages.AsNoTracking()
            .Where(c => docIds.Contains(c.DocumentId)).ToListAsync(cancellationToken);
        var commentsByDoc = comments.GroupBy(c => c.DocumentId).ToDictionary(g => g.Key, g => g.ToList());
        var references = await dbContext.DocumentReferences.AsNoTracking()
            .Where(r => docIds.Contains(r.ParentFolderId) || docIds.Contains(r.TargetDocumentId)).ToListAsync(cancellationToken);
        var tags = await dbContext.DocumentTags.AsNoTracking()
            .Where(t => docIds.Contains(t.DocumentId)).ToListAsync(cancellationToken);
        var tagsByDoc = tags.GroupBy(t => t.DocumentId).ToDictionary(g => g.Key, g => g.Select(t => t.Tag).ToList());
        var maskVersions = await dbContext.MaskVersions.AsNoTracking()
            .Where(v => documents.Select(d => d.MaskVersionId).Distinct().Contains(v.Id)).ToListAsync(cancellationToken);
        var maskVersionById = maskVersions.ToDictionary(v => v.Id);
        var maskIds = maskVersions.Select(v => v.MaskId).Distinct().ToList();
        var masksById = await dbContext.Masks.AsNoTracking().Where(m => maskIds.Contains(m.Id)).ToDictionaryAsync(m => m.Id, cancellationToken);
        var labelIds = documents.Where(d => d.SensitivityLabelId != null).Select(d => d.SensitivityLabelId!.Value).Distinct().ToList();
        var labelNames = await dbContext.SensitivityLabelDefinitions.AsNoTracking()
            .Where(l => labelIds.Contains(l.Id)).ToDictionaryAsync(l => l.Id, l => l.Name, cancellationToken);

        var resource = new SourceExporterTargetStateResource
        {
            TargetId = target.Id,
            SourceExporterId = target.SourceExporterId,
            SourceArchiveId = target.SourceArchiveId,
            TargetRootDocumentId = target.TargetRootDocumentId,
        };

        foreach (var doc in documents)
        {
            var docVersions = versionsByDoc.GetValueOrDefault(doc.Id) ?? [];
            var current = docVersions.FirstOrDefault(v => v.Id == doc.CurrentVersionId) ?? docVersions.OrderByDescending(v => v.VersionNumber).FirstOrDefault();
            MaskVersion? maskVersion = doc.MaskVersionId != Guid.Empty && maskVersionById.TryGetValue(doc.MaskVersionId, out var mv) ? mv : null;
            var values = valuesByDoc.GetValueOrDefault(doc.Id) ?? [];
            var grants = (aclByDoc.GetValueOrDefault(doc.Id) ?? []).Select(a => new MigrationAclGrantPayload(
                a.UserId, a.GroupId, a.ServiceAccountId,
                a.CanSee, a.CanReadContent, a.CanEditContent, a.CanEditIndexData,
                a.CanDelete, a.CanCreateSubItems, a.CanMove, a.CanManagePermissions, a.CanAnnotate)).ToList();
            var docResource = new TargetDocumentStateResource
            {
                SourceId = doc.OriginDocumentId!.Value,
                DocumentId = doc.Id,
                ParentDocumentId = doc.ParentId,
                Name = doc.Name,
                IsFolder = docVersions.Count == 0,
                MaskName = maskVersion?.Name,
                MaskId = maskVersion?.MaskId,
                MaskVersionId = maskVersion?.Id,
                SensitivityLabel = doc.SensitivityLabelId is { } sl && labelNames.TryGetValue(sl, out var labelName) ? labelName : null,
                BreaksInheritance = doc.BreaksInheritance,
                Etag = $"\"{doc.ConcurrencyToken}\"",
                CurrentVersionId = current?.Id,
                CurrentVersionSha256 = current?.Sha256Hash,
                AclFingerprint = OfflineSyncFingerprint.AclSet(doc.BreaksInheritance, grants),
                Tags = tagsByDoc.GetValueOrDefault(doc.Id) ?? [],
            };
            foreach (var v in docVersions)
            {
                docResource.Versions.Add(new TargetVersionStateResource
                {
                    Id = v.Id,
                    VersionNumber = v.VersionNumber,
                    Sha256 = v.Sha256Hash ?? string.Empty,
                    FiledAt = v.CreatedAt,
                    FileExtension = Path.GetExtension(v.ObjectKey),
                    Comment = v.Comment,
                    DocumentDate = v.DocumentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DocumentTime = v.DocumentTime?.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                    OcrLanguages = v.OcrLanguages,
                });
            }

            foreach (var byField in values.GroupBy(v => v.FieldDefinitionId))
            {
                var list = byField.OrderBy(v => v.Ordinal).ThenBy(v => v.Id).Select(v => v.Value).ToList();
                docResource.IndexFingerprints.Add(new TargetFieldFingerprintResource
                {
                    FieldDefinitionId = byField.Key,
                    Fingerprint = OfflineSyncFingerprint.IndexField(list),
                });
            }

            foreach (var a in annotationsByDoc.GetValueOrDefault(doc.Id) ?? [])
            {
                docResource.Annotations.Add(new TargetAnnotationStateResource
                {
                    Id = a.Id,
                    DocumentVersionId = a.DocumentVersionId,
                    Fingerprint = OfflineSyncFingerprint.Annotation(a.PageIndex, (int)a.Kind, a.PositionX, a.PositionY,
                        a.Width, a.Height, a.Points, a.Text, a.Color, null),
                });
            }

            foreach (var c in commentsByDoc.GetValueOrDefault(doc.Id) ?? [])
            {
                docResource.Comments.Add(new TargetCommentStateResource
                {
                    Id = c.Id,
                    ParentMessageId = c.ParentMessageId,
                    BodyFingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(c.Body))),
                });
            }

            foreach (var r in references.Where(r => r.TargetDocumentId == doc.Id))
            {
                docResource.References.Add(new TargetReferenceStateResource
                {
                    Id = r.Id,
                    ParentFolderId = r.ParentFolderId,
                    TargetDocumentId = r.TargetDocumentId,
                });
            }

            resource.Documents.Add(docResource);
        }

        var links = await dbContext.SourceExporterEntityLinks.AsNoTracking()
            .Where(l => l.TenantId == tenantId && l.SourceExporterId == target.SourceExporterId && l.SourceArchiveId == target.SourceArchiveId)
            .ToListAsync(cancellationToken);
        var linkState = links.Select(l => new TargetEntityLinkStateResource
        {
            Kind = (int)l.Kind,
            SourceEntityId = l.SourceEntityId,
            TargetEntityId = l.TargetEntityId,
            IsGroup = l.Kind == SourceExporterEntityKind.Group,
        }).ToList();

        foreach (var link in linkState)
        {
            if (link.Kind == (int)SourceExporterEntityKind.User)
            {
                var user = await dbContext.Users.AsNoTracking().Where(u => u.Id == link.TargetEntityId)
                    .Select(u => new { u.Email, u.DisplayName, u.IsActive, u.ClearanceRank }).SingleOrDefaultAsync(cancellationToken);
                if (user is not null)
                {
                    link.Name = user.DisplayName;
                    link.Email = user.Email;
                    link.Fingerprint = OfflineSyncFingerprint.User(user.Email, user.DisplayName, user.IsActive, user.ClearanceRank);
                }
            }
            else if (link.Kind == (int)SourceExporterEntityKind.Group)
            {
                var group = await dbContext.Groups.AsNoTracking().Where(g => g.Id == link.TargetEntityId)
                    .Select(g => new { g.Name, g.ClearanceRank }).SingleOrDefaultAsync(cancellationToken);
                if (group is not null)
                {
                    link.Name = group.Name;
                    link.Fingerprint = OfflineSyncFingerprint.Group(group.Name, group.ClearanceRank);
                }
            }
            else if (link.Kind == (int)SourceExporterEntityKind.Label)
            {
                var label = await dbContext.SensitivityLabelDefinitions.AsNoTracking().Where(l => l.Id == link.TargetEntityId)
                    .Select(l => new { l.Name, l.Rank, l.Color, l.Watermark, l.RetiredAt }).SingleOrDefaultAsync(cancellationToken);
                if (label is not null)
                {
                    link.Name = label.Name;
                    link.Fingerprint = OfflineSyncFingerprint.Label(label.Name, label.Rank, label.Color, label.Watermark, label.RetiredAt != null);
                }
            }
        }

        resource.Links = linkState;

        var masksByTargetId = masksById;
        var fieldsByVersion = await dbContext.FieldDefinitions.AsNoTracking()
            .Where(f => maskVersions.Select(v => v.Id).Contains(f.MaskVersionId))
            .ToListAsync(cancellationToken);
        var fieldsByVersionId = fieldsByVersion.GroupBy(f => f.MaskVersionId).ToDictionary(g => g.Key, g => g.ToList());
        var fieldLinkByTarget = linkState.Where(l => l.Kind == (int)SourceExporterEntityKind.FieldDefinition)
            .GroupBy(l => l.TargetEntityId).ToDictionary(g => g.Key, g => g.First().SourceEntityId);
        var versionLinks = linkState.Where(l => l.Kind == (int)SourceExporterEntityKind.MaskVersion)
            .GroupBy(l => l.TargetEntityId).ToDictionary(g => g.Key, g => g.First().SourceEntityId);
        foreach (var maskLink in linkState.Where(l => l.Kind == (int)SourceExporterEntityKind.Mask))
        {
            var currentVersion = await dbContext.MaskVersions.AsNoTracking()
                .SingleOrDefaultAsync(v => v.MaskId == maskLink.TargetEntityId && v.IsCurrent, cancellationToken);
            if (currentVersion is null)
            {
                continue;
            }

            var maskFields = fieldsByVersionId.GetValueOrDefault(currentVersion.Id) ?? [];
            var defaultLabelName = currentVersion.DefaultSensitivityLabelId is { } labelId
                ? await dbContext.SensitivityLabelDefinitions.AsNoTracking().Where(l => l.Id == labelId).Select(l => l.Name).SingleOrDefaultAsync(cancellationToken)
                : null;
            var maskState = new TargetMaskStateResource
            {
                SourceMaskId = maskLink.SourceEntityId,
                SourceMaskVersionId = versionLinks.GetValueOrDefault(currentVersion.Id, Guid.Empty),
                TargetMaskId = maskLink.TargetEntityId,
                TargetMaskVersionId = currentVersion.Id,
                Name = currentVersion.Name,
                Fingerprint = OfflineSyncFingerprint.MaskSchema(
                    currentVersion.Name, currentVersion.ReviewSlaDays, currentVersion.RetentionYears, defaultLabelName,
                    maskFields.Select(f => new MigrationFieldPayload(
                        fieldLinkByTarget.GetValueOrDefault(f.Id, Guid.Empty), f.Name, (int)f.DataType, f.IsRequired, f.IsList,
                        f.FormatPattern, f.MaxTextLength, f.MinValue, f.MaxValue))),
            };
            foreach (var field in maskFields)
            {
                maskState.Fields.Add(new TargetMaskFieldStateResource
                {
                    SourceFieldId = fieldLinkByTarget.GetValueOrDefault(field.Id, Guid.Empty),
                    TargetFieldId = field.Id,
                    Name = field.Name,
                    DataType = (int)field.DataType,
                    IsRequired = field.IsRequired,
                    IsList = field.IsList,
                    FormatPattern = field.FormatPattern,
                    MaxTextLength = field.MaxTextLength,
                    MinValue = field.MinValue,
                    MaxValue = field.MaxValue,
                });
            }

            resource.Masks.Add(maskState);
        }

        return resource;
    }

    private async Task<List<Guid>> SubtreeIdsAsync(Guid rootId, CancellationToken cancellationToken)
    {
        var result = new List<Guid> { rootId };
        var frontier = new List<Guid> { rootId };
        while (frontier.Count > 0)
        {
            var current = frontier;
            var next = await dbContext.Documents.AsNoTracking()
                .Where(d => d.ParentId != null && current.Contains(d.ParentId.Value))
                .Select(d => d.Id).ToListAsync(cancellationToken);
            var fresh = next.Where(id => !result.Contains(id)).ToList();
            if (fresh.Count == 0)
            {
                break;
            }

            result.AddRange(fresh);
            frontier = fresh;
        }

        return result;
    }
}
