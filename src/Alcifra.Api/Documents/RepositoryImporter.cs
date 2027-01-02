using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Errors;
using Alcifra.Api.Errors.Exceptions.Import;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Acl;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Groups;
using Alcifra.Domain.Masks;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Domain.Users;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents;

// How a merge-import handles an incoming leaf document whose name matches an existing document in the target
// folder (ADR "Leaf-document merge modes"). Only applies when merge = true; folders always merge by name.
public enum LeafMergeMode
{
    Rename,      // default + backward-compatible: create the leaf with an auto-renamed name (a distinct copy)
    NewVersion,  // append the incoming leaf's versions (renumbered, hash-deduped) onto the existing document
    Skip,        // drop the incoming leaf entirely, leaving the existing document untouched
}

// Imports an archive produced by RepositoryExporter (ADR "Repository import") into the caller's tenant, either
// grafted under a chosen folder or as a new repository. Recreates the folder tree, versions (+ blobs), index
// values, comments, and references with fresh Guids; maps referenced masks (well-known merged by id, custom
// created new) and principals (users matched by email, else a deactivated placeholder). ACL/workflow/hold state
// isn't in the archive, so it isn't restored; retention rides along via the mask. No schema change.
public sealed class RepositoryImporter
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AlcifraDbContext _dbContext;
    private readonly ICurrentTenantAccessor _tenant;
    private readonly IWellKnownMaskSeeder _seeder;
    private readonly RepositoryImportWriter _writer;

    public RepositoryImporter(AlcifraDbContext dbContext, IObjectStorageClient objectStorage, ICurrentTenantAccessor tenant, IWellKnownMaskSeeder seeder, IStorageQuotaService storageQuota, IDocumentIndexQueue indexQueue, ISearchablePdfQueue searchablePdfQueue, PersonalRepositoryProvisioner personalRepositories, PersonalMailboxProvisioner personalMailboxes, ILogger<RepositoryImporter> logger)
    {
        _identities = new ArchiveIdentityMapper(dbContext);
        _logger = logger;
        _dbContext = dbContext;
        _tenant = tenant;
        _seeder = seeder;
        _writer = new RepositoryImportWriter(
            dbContext, objectStorage, storageQuota, indexQueue, searchablePdfQueue, personalRepositories, personalMailboxes);
    }

    private readonly ILogger<RepositoryImporter> _logger;
    private readonly ArchiveIdentityMapper _identities;

    /// <param name="Relocated">
    /// How many documents were placed somewhere other than where the archive put them, because the personal
    /// space's first level would not hold them (#630). Reported rather than silent: a migration that moves a
    /// user's folder without saying so is indistinguishable from data loss to the user whose folder moved.
    /// </param>
    public sealed record ImportResult(Guid RootDocumentId, string RootName, int Documents, int Versions, int Comments, int Skipped, int Relocated = 0, IReadOnlyList<ImportRoot>? Roots = null);

    /// <summary>One root an archive imported (#3155): its new document id and its archived name.</summary>
    public sealed record ImportRoot(Guid DocumentId, string Name);

    // targetFolderId == null → the archive root becomes a new repository (a root document); otherwise the root is
    // grafted as a child of that folder. updateExisting: on a re-import (a document matched by its origin key),
    // false leaves the existing document untouched (only never-imported documents/versions are added — a
    // re-import of an unchanged archive is a no-op); true syncs the matched document (name/mask/index-data +
    // new versions). See ADR "Idempotent re-import". A zip needs random access: a stream that can seek is used as it
    // is, anything else is spooled to a temp file — NEVER copied whole into memory (issue #2612).
    public async Task<ImportResult> ImportAsync(Stream zipStream, Guid? targetFolderId, bool updateExisting, bool includePermissions, bool merge, LeafMergeMode leafMode, CancellationToken cancellationToken)
    {
        var tenantId = _tenant.TenantId ?? throw new NoTenantException();

        var (archive, spool) = await OpenZipAsync(zipStream, cancellationToken);
        using var archiveLifetime = archive;
        await using var spoolLifetime = spool;

        var manifest = ReadJson<ArchiveManifest>(archive, "manifest.json")
            ?? throw InvalidArchiveException.MissingManifest();
        if (manifest.FormatVersion != RepositoryExporter.FormatVersion)
        {
            throw new UnsupportedArchiveVersionException(manifest.FormatVersion);
        }

        var originTenant = manifest.Source.TenantId;
        var masks = ReadJson<List<ArchiveMask>>(archive, "masks/masks.json") ?? [];
        var principals = ReadJson<ArchivePrincipals>(archive, "principals/principals.json") ?? new ArchivePrincipals([], [], [], []);
        var documents = ReadLines<ArchiveDocument>(archive, "tree/documents.jsonl");
        var versions = ReadLines<ArchiveVersion>(archive, "tree/versions.jsonl");
        var indexValues = ReadLines<ArchiveIndexValue>(archive, "tree/index-data.jsonl");
        // The chat thread lives in "tree/chat.jsonl" since issue #382 (it was "tree/comments.jsonl", with a
        // "parentCommentId" field). No compatibility shim: FormatVersion was bumped instead, so a pre-#382
        // archive is rejected loudly by the check above rather than importing with its threads silently missing.
        var comments = ReadLines<ArchiveChatMessage>(archive, "tree/chat.jsonl");
        var annotations = ReadLines<ArchiveAnnotation>(archive, "tree/annotations.jsonl");
        var references = ReadLines<ArchiveReference>(archive, "tree/references.jsonl");
        var aclEntries = includePermissions ? ReadLines<ArchiveAcl>(archive, "acl/acl.jsonl") : [];

        if (targetFolderId is { } tid && !await _dbContext.Documents.AnyAsync(d => d.Id == tid, cancellationToken))
        {
            throw new ImportTargetNotFoundException();
        }

        // An import is ONE unit of work (ADR 0614). The phases below need several SaveChanges — a document must
        // exist before its child can parent onto it, index values before the mask assignment that validates
        // against them — and without a transaction each of those is a point where a failure leaves a partial tree
        // behind: half an archive, filed, with no record of what was missing. A real migration hit this three
        // times. The transaction starts HERE rather than at the top so it doesn't span the zip parsing above.
        //
        // Two consequences worth knowing. The outbox queues and the quota adjuster run on this same scoped
        // DbContext, so they enrol automatically and roll back with everything else — no index or OCR job is left
        // pointing at a document that no longer exists, and the quota doesn't count bytes that went away. But the
        // BLOBS are already in object storage by then (written before the rows that reference them, so the
        // ordering can never produce a row pointing at a missing object), and a rollback cannot recall them: a
        // failed import leaks orphaned objects. That is the deliberate trade — an invisible, sweepable object
        // costs storage, whereas a half-imported tree costs the operator their confidence in the archive.
        await using var transaction = await _dbContext.Database.BeginTransactionAsync(cancellationToken);

        await _seeder.EnsureWellKnownMasksAsync(tenantId, cancellationToken);

        // Sensitivity labels (ADR "Classification in export/import"): merge the archive's label catalog into the
        // destination tenant by name — create any that are missing (with the archived rank/colour/watermark),
        // leave existing ones' config untouched — and build a name → id map that documents + mask defaults resolve
        // against. Labels are document classification metadata, so they travel regardless of the permissions toggle.
        var archiveLabels = ReadJson<List<ArchiveLabel>>(archive, "labels/labels.json") ?? [];
        var labelMap = await _identities.EnsureLabelsAsync(archiveLabels, tenantId, cancellationToken);

        // Match archive documents to already-imported ones by their origin key. A matched document is reused
        // (its target id seeds docMap); an unmatched one is created fresh. updateExisting decides whether a
        // matched document is also synced.
        var archiveDocIds = documents.Select(d => d.Id).ToList();
        var existingByOrigin = await _dbContext.Documents
            .Where(d => d.OriginTenantId == originTenant && d.OriginDocumentId != null && archiveDocIds.Contains(d.OriginDocumentId!.Value))
            .ToDictionaryAsync(d => d.OriginDocumentId!.Value, d => d.Id, cancellationToken);

        var docMap = new Dictionary<Guid, Guid>(existingByOrigin);
        var newDocs = documents.Where(d => !existingByOrigin.ContainsKey(d.Id)).ToList();
        var updatedDocs = updateExisting ? documents.Where(d => existingByOrigin.ContainsKey(d.Id)).ToList() : [];

        // Every anchor the archive names (#3155), primary first; an older single-root archive has no `roots`.
        var declaredRoots = new List<ManifestRoot>();
        var seenRootIds = new HashSet<Guid>();
        foreach (var declared in (manifest.Roots is { Count: > 0 } listed ? listed : [manifest.Root]).Prepend(manifest.Root))
        {
            if (seenRootIds.Add(declared.DocumentId))
            {
                declaredRoots.Add(declared);
            }
        }

        var rootsById = new Dictionary<Guid, ArchiveDocument>();
        foreach (var declared in declaredRoots)
        {
            rootsById[declared.DocumentId] = documents.SingleOrDefault(d => d.Id == declared.DocumentId)
                ?? throw InvalidArchiveException.MissingRoot();
        }

        var rootDoc = rootsById[manifest.Root.DocumentId];

        // Anchors nested inside another anchor stay in the outer subtree (#3155): only the top-most anchors become
        // new repositories (or grafted roots under the target folder).
        bool HasAnchorAncestor(ArchiveDocument doc)
        {
            var cursor = doc.ParentId;
            var hops = 0;
            while (cursor is { } parentId && hops++ <= documents.Count)
            {
                if (rootsById.ContainsKey(parentId))
                {
                    return true;
                }

                cursor = documents.FirstOrDefault(d => d.Id == parentId)?.ParentId;
            }

            return false;
        }

        var topRootDocs = declaredRoots.Select(r => rootsById[r.DocumentId]).Where(d => !HasAnchorAncestor(d)).ToList();
        if (topRootDocs.Count == 0)
        {
            topRootDocs = [rootDoc];
        }

        var topRootIds = topRootDocs.Select(d => d.Id).ToHashSet();

        // Merge planning (ADR "Merge-into-existing import"): when merging into a target folder, an archive folder
        // whose name matches an existing folder under its (resolved) parent is reused rather than created — an
        // overlay of the two trees. A leaf document, or a folder under a to-be-created parent, is always created
        // (auto-renamed on a name clash). This runs read-only before mask mapping so it knows which documents are
        // actually created. Non-merge modes create every new document (mergedIds empty).
        var archiveHasVersions = versions.Select(v => v.DocumentId).ToHashSet();
        var childrenByArchiveParent = documents.Where(d => d.ParentId is not null)
            .GroupBy(d => d.ParentId!.Value).ToDictionary(g => g.Key, g => g.ToList());
        var mergedIds = new HashSet<Guid>();
        // Leaf-conflict handling (ADR "Leaf-document merge modes"): an incoming leaf whose name matches an existing
        // document in the resolved target folder is, per leafMode, either appended-as-versions (NewVersion) or
        // dropped (Skip). Rename leaves it to the default create-with-unique-name path.
        var leafVersionMergeIds = new HashSet<Guid>(); // archive leaf id → append its versions to docMap[id]
        var skippedIds = new HashSet<Guid>();
        if (merge && targetFolderId is { } mergeTarget)
        {
            var walk = new Queue<(ArchiveDocument Doc, Guid ParentTarget)>();
            foreach (var eachRoot in topRootDocs)
            {
                walk.Enqueue((eachRoot, mergeTarget));
            }

            var walked = new HashSet<Guid>();
            while (walk.Count > 0)
            {
                var (doc, parentTarget) = walk.Dequeue();
                if (!walked.Add(doc.Id))
                {
                    continue;
                }

                Guid? resolvedTarget = null;
                if (existingByOrigin.TryGetValue(doc.Id, out var originMatch))
                {
                    resolvedTarget = originMatch; // already placed (a prior import) — descend into it
                }
                else if (!archiveHasVersions.Contains(doc.Id) && await FindFolderChildByNameAsync(parentTarget, doc.Name, cancellationToken) is { } existing)
                {
                    docMap[doc.Id] = existing;
                    mergedIds.Add(doc.Id);
                    resolvedTarget = existing;
                }
                else if (archiveHasVersions.Contains(doc.Id) && leafMode != LeafMergeMode.Rename
                    && await FindLeafChildByNameAsync(parentTarget, doc.Name, cancellationToken) is { } existingLeaf)
                {
                    if (leafMode == LeafMergeMode.NewVersion)
                    {
                        docMap[doc.Id] = existingLeaf;
                        leafVersionMergeIds.Add(doc.Id);
                    }
                    else
                    {
                        skippedIds.Add(doc.Id); // Skip: drop this leaf (and any subtree — not descended)
                    }
                }

                if (resolvedTarget is { } rt && childrenByArchiveParent.TryGetValue(doc.Id, out var kids))
                {
                    foreach (var kid in kids)
                    {
                        walk.Enqueue((kid, rt));
                    }
                }
            }
        }

        var createdIds = newDocs.Where(d => !mergedIds.Contains(d.Id) && !leafVersionMergeIds.Contains(d.Id) && !skippedIds.Contains(d.Id)).Select(d => d.Id).ToHashSet();
        var createdDocs = newDocs.Where(d => createdIds.Contains(d.Id)).ToList();
        var touchedDocs = createdDocs.Concat(updatedDocs).ToList();

        var userMap = await _identities.MapPrincipalsAsync(principals, tenantId, includePermissions, cancellationToken);

        // Only map (and create) masks actually referenced by a created/updated document.
        var neededMaskVersionIds = touchedDocs.Where(d => d.MaskVersionId is not null).Select(d => d.MaskVersionId!.Value).ToHashSet();
        var (maskVersionMap, fieldDefMap) = await _identities.MapMasksAsync(masks.Where(m => neededMaskVersionIds.Contains(m.Version.MaskVersionId)).ToList(), tenantId, labelMap, cancellationToken);

        // Phase A: persist the placeholder principals + new custom masks (assigns MaskVersion numbering).
        await _dbContext.SaveChangesAsync(cancellationToken);

        // Phase B: create the documents that weren't reused (origin-matched or merged) parent-before-child — each
        // round creates every one whose parent is now resolvable, commits so it can parent the next round, and
        // repeats. The root's parent is the target folder (graft/merge) or null (new repository). Sibling-name
        // clashes at the destination are auto-renamed.
        var maskIdByArchiveVersion = masks.ToDictionary(m => m.Version.MaskVersionId, m => m.MaskId);
        Guid? MaskIdOf(ArchiveDocument d) =>
            d.MaskVersionId is { } mv && maskIdByArchiveVersion.TryGetValue(mv, out var id) ? id : null;
        var relocated = 0;

        var toCreate = createdDocs.ToList();
        while (toCreate.Count > 0)
        {
            var ready = toCreate.Where(d => topRootIds.Contains(d.Id) || (d.ParentId is { } p && docMap.ContainsKey(p))).ToList();
            if (ready.Count == 0)
            {
                break;
            }

            foreach (var doc in ready)
            {
                var parentTargetId = topRootIds.Contains(doc.Id) ? targetFolderId : doc.ParentId is { } parent ? docMap[parent] : null;
                Guid? personalOwnerUserId = doc.PersonalOfUserId is { } archiveOwnerId
                    && userMap.TryGetValue(archiveOwnerId, out var owner)
                    && owner.UserId is { } ownerId
                        ? ownerId
                        : null;
                var placement = await _writer.ResolvePlacementAsync(
                    doc, parentTargetId, tenantId, personalOwnerUserId, MaskIdOf(doc), cancellationToken);
                if (placement.Relocated)
                {
                    relocated++;
                }

                if (placement.ExistingDocumentId is { } existingDocumentId)
                {
                    docMap[doc.Id] = existingDocumentId;
                    continue;
                }

                var name = await _writer.UniqueChildNameAsync(placement.ParentId, doc.Name, cancellationToken);
                var (createdByUserId, createdByServiceAccountId) = ResolveCreator(
                    doc.CreatedByUserId, doc.CreatedByServiceAccountId, userMap);
                docMap[doc.Id] = _writer.CreateDocument(
                    doc, tenantId, placement.ParentId, name, createdByUserId, createdByServiceAccountId, originTenant);
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
            toCreate = toCreate.Except(ready).ToList();
        }

        // Existing version numbers per updated document (so a sync only adds versions it doesn't already have).
        var updatedTargetIds = updatedDocs.Select(d => docMap[d.Id]).ToList();
        var existingVersionNumbers = updatedTargetIds.Count == 0
            ? []
            : (await _dbContext.DocumentVersions.Where(v => updatedTargetIds.Contains(v.DocumentId) && v.VersionNumber != null)
                .Select(v => new { v.DocumentId, v.VersionNumber }).ToListAsync(cancellationToken))
                .GroupBy(v => v.DocumentId).ToDictionary(g => g.Key, g => g.Select(x => x.VersionNumber!.Value).ToHashSet());

        // Phase C: versions (+ blobs), index values, comments, references. versionMap records the archive→new
        // version id for each version actually created this run — so annotations attach only to created versions
        // (a no-op re-import creates no versions ⇒ no duplicated annotations).
        var versionMap = new Dictionary<Guid, Guid>();
        foreach (var version in versions.Where(v => docMap.ContainsKey(v.DocumentId)))
        {
            var targetDocId = docMap[version.DocumentId];
            var isNew = createdIds.Contains(version.DocumentId);
            var isUpdated = updateExisting && existingByOrigin.ContainsKey(version.DocumentId);
            if (!isNew && !isUpdated)
            {
                continue; // matched + skip
            }

            if (isUpdated && version.VersionNumber is { } vn && existingVersionNumbers.TryGetValue(targetDocId, out var present) && present.Contains(vn))
            {
                continue; // the update already has this version
            }

            await ImportVersionAsync(version, targetDocId, tenantId, archive, userMap, versionMap, cancellationToken);
        }

        // Leaf-merge (ADR "Leaf-document merge modes", NewVersion mode): append each incoming leaf's versions onto
        // the matched existing document — renumbered after its current highest version, in archive order, skipping
        // any whose content hash the target already has (so a re-merge doesn't duplicate).
        var appendedVersions = 0;
        foreach (var group in versions.Where(v => leafVersionMergeIds.Contains(v.DocumentId)).GroupBy(v => v.DocumentId))
        {
            var targetDocId = docMap[group.Key];
            var existing = await _dbContext.DocumentVersions
                .Where(v => v.DocumentId == targetDocId)
                .Select(v => new { v.VersionNumber, v.Sha256Hash })
                .ToListAsync(cancellationToken);
            var hashes = existing.Where(v => v.Sha256Hash != null).Select(v => v.Sha256Hash!).ToHashSet(StringComparer.OrdinalIgnoreCase);

            // Under the document's advisory lock (ADR 1113): a concurrent upload must not take the same number. The
            // local increment in the loop then walks past the versions THIS import appends — they are tracked in the
            // context, not yet in the database, so the helper's read cannot see them.
            var nextNumber = await DocumentVersionNumbers.NextAsync(_dbContext, targetDocId, cancellationToken);

            foreach (var version in group.OrderBy(v => v.VersionNumber ?? 0))
            {
                if (version.Sha256 is { } sha && hashes.Contains(sha))
                {
                    continue; // identical content already present
                }

                await ImportVersionAsync(version, targetDocId, tenantId, archive, userMap, versionMap, cancellationToken, versionNumberOverride: nextNumber);
                if (version.Sha256 is { } s)
                {
                    hashes.Add(s);
                }

                nextNumber++;
                appendedVersions++;
            }
        }

        // Index values: a new document gets the archive's; an updated one has its set replaced.
        var updatedTargetIdSet = updatedTargetIds.ToHashSet();
        if (updatedTargetIdSet.Count > 0)
        {
            var stale = await _dbContext.FieldValues.Where(f => updatedTargetIdSet.Contains(f.DocumentId)).ToListAsync(cancellationToken);
            _dbContext.FieldValues.RemoveRange(stale);
        }

        foreach (var value in indexValues)
        {
            if (docMap.TryGetValue(value.DocumentId, out var newDocId)
                && (createdIds.Contains(value.DocumentId) || updatedTargetIdSet.Contains(newDocId))
                && fieldDefMap.TryGetValue(value.FieldDefinitionId, out var newFieldId))
            {
                _dbContext.FieldValues.Add(new FieldValue { Id = Guid.NewGuid(), TenantId = tenantId, DocumentId = newDocId, FieldDefinitionId = newFieldId, Value = value.Value, Ordinal = value.Ordinal });
            }
        }

        // Annotations (notes + markup shapes, ADR "Annotations in export/import") — attach to every version
        // actually created this run (versionMap), so they ride onto new documents AND newly-added versions on
        // updated documents, without duplicating on a no-op re-import (which creates no versions).
        foreach (var annotation in annotations.Where(a => versionMap.ContainsKey(a.DocumentVersionId) && docMap.ContainsKey(a.DocumentId)))
        {
            var (userId, svcId) = ResolveCreator(annotation.CreatedByUserId, annotation.CreatedByServiceAccountId, userMap);
            _writer.AddAnnotation(
                annotation, docMap[annotation.DocumentId], versionMap[annotation.DocumentVersionId], tenantId, userId, svcId);
        }

        // Chat messages + references are recreated only for brand-new documents (they carry no origin key, so
        // re-importing them onto a matched document would duplicate them).
        var messageMap = new Dictionary<Guid, Guid>();
        foreach (var message in comments.Where(c => c.ParentMessageId is null && createdIds.Contains(c.DocumentId)))
        {
            AddChatMessage(message, messageMap, docMap, tenantId, null, userMap);
        }

        foreach (var message in comments.Where(c => c.ParentMessageId is not null && createdIds.Contains(c.DocumentId) && messageMap.ContainsKey(c.ParentMessageId!.Value)))
        {
            AddChatMessage(message, messageMap, docMap, tenantId, messageMap[message.ParentMessageId!.Value], userMap);
        }

        foreach (var reference in references.Where(r => createdIds.Contains(r.ParentFolderId) && docMap.ContainsKey(r.TargetDocumentId)))
        {
            var (userId, svcId) = ResolveCreator(reference.CreatedByUserId, reference.CreatedByServiceAccountId, userMap);
            _writer.AddReference(
                reference, docMap[reference.ParentFolderId], docMap[reference.TargetDocumentId], tenantId, userId, svcId);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Phase D: apply name/mask to created + updated documents now that index values exist (the required-field
        // trigger, ADR 0176, validates against them).
        foreach (var doc in touchedDocs)
        {
            var targetId = docMap[doc.Id];
            if (updateExisting && existingByOrigin.ContainsKey(doc.Id))
            {
                var entity = await _dbContext.Documents.SingleAsync(d => d.Id == targetId, cancellationToken);
                // Sync a matched document to the archive: take the archive name unless a different sibling already
                // holds it (then keep the current name rather than fail on the uniqueness check), and refresh the
                // inheritance flag.
                var clash = await _dbContext.Documents.AnyAsync(d => d.ParentId == entity.ParentId && d.Id != entity.Id && d.Name == doc.Name, cancellationToken);
                if (!clash)
                {
                    entity.Name = doc.Name;
                }

                entity.BreaksInheritance = doc.BreaksInheritance;
            }

            var mappedMaskVersionId = doc.MaskVersionId is { } mv && maskVersionMap.TryGetValue(mv, out var mapped)
                ? mapped
                : (Guid?)null;
            await _writer.FinalizeDocumentAsync(
                targetId, mappedMaskVersionId, MaskIdOf(doc), doc.SensitivityLabel, labelMap, cancellationToken);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        // Phase E: ACL grants (opt-in, ADR "ACL in export/import"). New documents get the archived grants; an
        // updated document has its grants replaced; a matched-but-skipped one is left untouched. Groups are
        // matched by name (a placeholder is created if absent); users/service-accounts reuse the principal map.
        if (includePermissions && aclEntries.Count > 0)
        {
            var groupMap = await _identities.MapGroupsAsync(principals.Groups, tenantId, cancellationToken);
            var updatedTargets = updatedDocs.Select(d => docMap[d.Id]).ToHashSet();
            if (updatedTargets.Count > 0)
            {
                _dbContext.AclEntries.RemoveRange(await _dbContext.AclEntries.Where(a => updatedTargets.Contains(a.DocumentId)).ToListAsync(cancellationToken));
            }

            foreach (var acl in aclEntries)
            {
                if (!docMap.TryGetValue(acl.DocumentId, out var targetDocId)
                    || !(createdIds.Contains(acl.DocumentId) || (updateExisting && existingByOrigin.ContainsKey(acl.DocumentId))))
                {
                    continue;
                }

                var userId = acl.UserId is { } u && userMap.TryGetValue(u, out var ur) ? ur.UserId : null;
                var svcId = acl.ServiceAccountId is { } s && userMap.TryGetValue(s, out var sr) ? sr.ServiceAccountId : null;
                var groupId = acl.GroupId is { } g && groupMap.TryGetValue(g, out var gid) ? gid : (Guid?)null;
                await _writer.AddAclEntryAsync(targetDocId, acl, tenantId, userId, groupId, svcId, cancellationToken);
            }

            // Group memberships (ADR "Group memberships in export") — additively add each archived edge (group +
            // user resolved through the maps) that isn't already present; never remove an existing member.
            foreach (var m in principals.Memberships)
            {
                if (groupMap.TryGetValue(m.GroupId, out var gid)
                    && userMap.TryGetValue(m.UserId, out var ur) && ur.UserId is { } uid)
                {
                    await _writer.AddGroupMembershipAsync(gid, uid, tenantId, cancellationToken);
                }
            }

            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        // Add the imported blobs' bytes to the tenant's used-storage counter (ADR "Per-tenant storage quota").
        await _writer.AdjustQuotaAsync(tenantId, cancellationToken);

        // Enqueue every created/updated document for search indexing — without this the imported documents exist in
        // the database but are invisible to full-text search (ADR 0526 reindex path; the same enqueue the normal
        // create/upload paths use).
        await _writer.EnqueueIndexAsync(touchedDocs.Select(d => docMap[d.Id]).ToList(), cancellationToken);

        // Trigger the TIFF/PDF → searchable-PDF (OCR) conversion for the imported versions (ADR 0527) — the same
        // successor an uploaded TIFF/PDF gets; the worker does the OCR off the request path; exclusions (an
        // electronic invoice, ADR 1180) are handled by the shared writer.
        await _writer.FlushSearchableJobsAsync(tenantId, cancellationToken);

        // Everything above becomes visible at once, or not at all. Committing last — after the outbox rows — is
        // what makes the queued work and the documents it refers to appear in the same instant.
        await transaction.CommitAsync(cancellationToken);

        if (relocated > 0)
        {
            // Warning, not Information: a document is not where the archive said it would be, and the operator
            // is the only one who can tell whether that matters (ADR 0626 — a silent degrade says so).
            _logger.LogWarning(
                "Import: {Relocated} document(s) could not be placed at a personal space's first level and were "
                + "moved into {Fallback} or merged onto the space's existing notebook/mailbox",
                relocated, PersonalFolders.MyDocuments);
        }

        var importedRoots = topRootDocs.Select(d => new ImportRoot(docMap[d.Id], d.Name)).ToList();
        return new ImportResult(docMap[rootDoc.Id], rootDoc.Name, docMap.Count, versions.Count(v => createdIds.Contains(v.DocumentId)), messageMap.Count, existingByOrigin.Count, relocated, importedRoots);
    }



    // Opens the archive over a source for which the zip's random access actually means something: the caller's own
    // stream where it can seek (the form's buffered upload can), else a temp file spooled from it, gone when disposed.
    // The caller's stream is left open. What this replaces copied the ENTIRE upload into a MemoryStream (issue #2612).
    private static async Task<(ZipArchive Archive, FileStream? Spool)> OpenZipAsync(Stream source, CancellationToken cancellationToken)
    {
        if (source.CanSeek)
        {
            return (new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true), null);
        }

        var spool = new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose);
        try
        {
            await source.CopyToAsync(spool, cancellationToken);
            spool.Position = 0;
            return (new ZipArchive(spool, ZipArchiveMode.Read, leaveOpen: true), spool);
        }
        catch
        {
            await spool.DisposeAsync();
            throw;
        }
    }

    private async Task ImportVersionAsync(ArchiveVersion version, Guid newDocId, Guid tenantId, ZipArchive archive, IReadOnlyDictionary<Guid, PrincipalRef> userMap, Dictionary<Guid, Guid> versionMap, CancellationToken cancellationToken, int? versionNumberOverride = null)
    {
        if (version.BlobRef is not { } blobRef || archive.GetEntry($"blobs/{blobRef}") is not { } entry)
        {
            throw InvalidArchiveException.MissingBlob();
        }

        var (userId, svcId) = ResolveCreator(version.CreatedByUserId, version.CreatedByServiceAccountId, userMap);
        await using var open = entry.Open();
        var (newVersionId, _) = await _writer.AddVersionFromStreamAsync(
            version, newDocId, tenantId, open, userId, svcId, versionNumberOverride, cancellationToken);
        versionMap[version.Id] = newVersionId;
    }

    private void AddChatMessage(ArchiveChatMessage message, Dictionary<Guid, Guid> messageMap, IReadOnlyDictionary<Guid, Guid> docMap, Guid tenantId, Guid? parentMessageId, IReadOnlyDictionary<Guid, PrincipalRef> userMap)
    {
        var (userId, svcId) = ResolveCreator(message.CreatedByUserId, message.CreatedByServiceAccountId, userMap);
        messageMap[message.Id] = _writer.AddChatMessage(
            message, docMap[message.DocumentId], parentMessageId, tenantId, userId, svcId,
            archiveUserId => userMap.TryGetValue(archiveUserId, out var mapped) ? mapped.UserId : null);
    }



    private (Guid? UserId, Guid? ServiceAccountId) ResolveCreator(Guid? archiveUserId, Guid? archiveServiceAccountId, IReadOnlyDictionary<Guid, PrincipalRef> userMap)
    {
        if (archiveUserId is { } u && userMap.TryGetValue(u, out var byUser))
        {
            return (byUser.UserId, byUser.ServiceAccountId);
        }

        if (archiveServiceAccountId is { } s && userMap.TryGetValue(s, out var bySvc))
        {
            return (bySvc.UserId, bySvc.ServiceAccountId);
        }

        // A creator that didn't map (e.g. a principal absent from the archive) is attributed to the importer.
        return (_importerUserId, null);
    }

    private Guid? _importerUserId;

    // The importing admin — the fallback author for any archived creator that isn't in the archive's principals.
    public void SetImporter(Guid? userId) => _importerUserId = userId;

    // The id of an existing *folder* (a document with no versions) named `name` directly under `parentId`, for the
    // merge overlay (ADR "Merge-into-existing import"); null if there's none. A same-named leaf document doesn't
    // match — the incoming folder is created (auto-renamed) rather than merged into a non-folder.
    private async Task<Guid?> FindFolderChildByNameAsync(Guid parentId, string name, CancellationToken cancellationToken)
    {
        var candidates = await _dbContext.Documents.Where(d => d.ParentId == parentId && d.Name == name).Select(d => d.Id).ToListAsync(cancellationToken);
        foreach (var id in candidates)
        {
            if (!await _dbContext.DocumentVersions.AnyAsync(v => v.DocumentId == id, cancellationToken))
            {
                return id;
            }
        }

        return null;
    }

    // A same-named existing leaf (a document that has versions) under parentId — the merge-conflict target for
    // NewVersion/Skip (ADR "Leaf-document merge modes"). Null if none (or only a same-named folder exists).
    private async Task<Guid?> FindLeafChildByNameAsync(Guid parentId, string name, CancellationToken cancellationToken)
    {
        var candidates = await _dbContext.Documents.Where(d => d.ParentId == parentId && d.Name == name).Select(d => d.Id).ToListAsync(cancellationToken);
        foreach (var id in candidates)
        {
            if (await _dbContext.DocumentVersions.AnyAsync(v => v.DocumentId == id, cancellationToken))
            {
                return id;
            }
        }

        return null;
    }

    private static T? ReadJson<T>(ZipArchive archive, string name)
    {
        if (archive.GetEntry(name) is not { } entry)
        {
            return default;
        }

        using var stream = entry.Open();
        return JsonSerializer.Deserialize<T>(stream, Json);
    }

    private static List<T> ReadLines<T>(ZipArchive archive, string name)
    {
        var result = new List<T>();
        if (archive.GetEntry(name) is not { } entry)
        {
            return result;
        }

        using var reader = new StreamReader(entry.Open());
        for (var line = reader.ReadLine(); line is not null; line = reader.ReadLine())
        {
            if (!string.IsNullOrWhiteSpace(line) && JsonSerializer.Deserialize<T>(line, Json) is { } row)
            {
                result.Add(row);
            }
        }

        return result;
    }
}
