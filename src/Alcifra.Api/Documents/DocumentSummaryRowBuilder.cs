using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Audience;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

/// <summary>
/// Builds a <see cref="DocumentSummaryResource"/> from <see cref="DocumentSummaryRow"/>s, for the children
/// listing and for the single row a finalize returns (2026-12-28 analysis: drop the post-upload folder relist).
/// </summary>
/// <remarks>
/// One projection: the listing and the finalize response must say the same thing about a row, or a client that
/// inserts the finalized row into its folder would show something the next listing changes.
/// </remarks>
public sealed class DocumentSummaryRowBuilder(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IMaskContainmentProvider containment,
    ICurrentTenantAccessor currentTenantAccessor,
    ICurrentUserAccessor currentUserAccessor,
    IReadOnlyList<ModuleLoader.LoadedModule> modules,
    IDavCollectionKindRegistry davKinds,
    EncryptedForCaller encryptedFor,
    ILogger<DocumentSummaryRowBuilder> logger)
{
    internal async Task<List<DocumentSummaryResource>> BuildAsync(
        IReadOnlyList<DocumentSummaryRow> page,
        IReadOnlyDictionary<Guid, EffectiveRights> rightsByRow,
        MaskContainmentRules rules,
        CancellationToken cancellationToken)
    {
        // Once per page, beside the rules, for the same reason they are: a per-row resolution would mean
        // an activation query per listed folder (ADR 0557 — one read, many follows).
        var nameVocabularies = await ModuleVocabularies.NamesForTenantAsync(
            modules, dbContext, logger, DateTimeOffset.UtcNow, cancellationToken);

        var children = page.Select(d => new DocumentSummaryResource
        {
            Id = d.Id,
            Name = d.Name,
            PersonalKind = d.PersonalKind,
            HasChildren = d.HasChildren,
            HasVersions = d.HasVersions,
            IsFolder = rules.IsFolderRow(d.MaskId, d.HasVersions),
            HasSubfolders = d.HasSubfolders,
            HasReferences = d.HasReferences,
            OnLegalHold = d.OnLegalHold,
            CheckedOut = d.CheckedOutByUserId != null,
            CheckedOutByMe = d.CheckedOutByUserId == currentUserAccessor.UserId,
            CheckedOutByName = d.CheckedOutByName ?? string.Empty,
            FileExtension = Path.GetExtension(d.LatestObjectKey ?? string.Empty),
            DocumentType = d.DocumentType ?? string.Empty,
            DocumentDate = d.DocumentDate,
            DocumentTime = d.DocumentTime,
            SizeBytes = d.SizeBytes,
            Tags = d.Tags,
            CreatedBy = d.CreatedByName ?? string.Empty,
            // isPersonalRoot is false by construction: a personal space is a ROOT document, so it is never
            // itself a listed child. Its own resource answers this separately.
            Admits = CreatableChildren.For(rules, d.Id, d.MaskId, isPersonalRoot: false, nameVocabularies),
            Icon = rules.IconOf(d.MaskId),
            SensitivityLabelId = d.SensitivityLabelId,
            SensitivityLabelName = d.SensitivityLabelName ?? string.Empty,
            SensitivityLabelColor = d.SensitivityLabelColor,
            VersionCount = d.VersionCount,
            VersionCreatedAt = d.VersionCreatedAt,
            Links = RowLinks(d),
        }).ToList();

        var maskOf = page.ToDictionary(d => d.Id, d => d.MaskId);
        RowCapabilities.Stamp(children, r => r.Id,
            r => ChildCreationPolicy.AdmitsPlainChild(maskOf[r.Id], parentIsPersonalRoot: false), rightsByRow, r => maskOf[r.Id]);
        var encryptedForRows = await encryptedFor.ForRowsAsync(page.Select(d => (d.Id, d.MaskId)), cancellationToken);
        children.ForEach(c => c.EncryptedForCaller = encryptedForRows.GetValueOrDefault(c.Id));

        var entries = page.Where(d => d.MaskId == WellKnownMaskIds.PasswordEntry).Select(d => d.Id).ToList();
        var codes = await PasswordStores.PasswordIndexValues.LoadAsync(dbContext, entries, cancellationToken);
        children.ForEach(c =>
        {
            c.HasCode = codes.GetValueOrDefault(c.Id)?.HasCode ?? false;
            c.HasPasskey = codes.GetValueOrDefault(c.Id)?.HasPasskey ?? false;
        });

        return children;
    }

    /// <summary>The finished row for one document, or null when it does not exist or the caller cannot see it.</summary>
    public async Task<DocumentSummaryResource?> BuildSingleAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if (currentTenantAccessor.TenantId is not { } tenantId)
        {
            return null;
        }

        var rules = await containment.ForAsync(dbContext, tenantId, cancellationToken);
        var baseRows = await DocumentSummaryQueries.BaseRows(
                dbContext, dbContext.Documents.Where(d => d.Id == documentId))
            .ToListAsync(cancellationToken);
        var rows = await DocumentSummaryQueries.CompleteAsync(dbContext, baseRows, cancellationToken);
        if (rows.Count == 0)
        {
            return null;
        }

        var rightsByRow = await access.GetCallerRightsForManyAsync([documentId], cancellationToken);
        if (!rightsByRow.TryGetValue(documentId, out var rights) || !rights.CanSee)
        {
            return null;
        }

        var built = await BuildAsync(rows, rightsByRow, rules, cancellationToken);
        return built[0];
    }

    /// <summary>The addresses a listed row carries — see the call site for which rels belong here and why.</summary>
    private List<Link> RowLinks(DocumentSummaryRow d)
    {
        var links = new List<Link>
        {
            new("self", $"/api/documents/{d.Id}", "GET"),
            new("chat", $"/api/documents/{d.Id}/chat", "GET"),
            new("versions", $"/api/documents/{d.Id}/versions", "GET"),
            new("children", $"/api/documents/{d.Id}/children", "GET"),
            // The combined upload start (duplicate probe + child + Pending version + presigned PUT in one
            // request; ADR 1285). Unconditional like `children`: the endpoint enforces rights and containment
            // itself, and a client holding a listing row follows this rel rather than composing a path.
            new("uploads", $"/api/documents/{d.Id}/uploads", "POST"),
            new("mask", $"/api/documents/{d.Id}/mask", "GET"),
            new("index-data", $"/api/documents/{d.Id}/index-data", "GET"),
            new("references", $"/api/documents/{d.Id}/references", "GET"),
            new("referencing-folders", $"/api/documents/{d.Id}/referencing-folders", "GET"),
        };

        if (WellKnownMaskIds.TypedFolderRules.FirstOrDefault(r => r.FolderMaskId == d.MaskId) is { } rule
            && rule.Admits.Any(a => a.MaskId == WellKnownMaskIds.Note))
        {
            links.Add(new Link("sections", $"/api/documents/{d.Id}/sections", "POST"));
            links.Add(new Link("notes", $"/api/documents/{d.Id}/notes", "POST"));
        }

        if (ChildCreationPolicy.AdmitsTypedItem(d.MaskId, WellKnownMaskIds.Contact))
        {
            links.Add(new Link("contacts", $"/api/documents/{d.Id}/contacts", "POST"));
        }

        if (davKinds.AdmitsCalendarEntryCreation(d.MaskId))
        {
            links.Add(new Link("appointments", $"/api/documents/{d.Id}/appointments", "POST"));
        }

        return links;
    }
}
