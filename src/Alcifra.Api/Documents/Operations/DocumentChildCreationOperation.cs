using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Audience;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Api.Errors.Exceptions.PasswordStores;
using TypedFolderContainmentException = Alcifra.Api.Errors.Exceptions.Documents.TypedFolderContainmentException;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Acl;
using Alcifra.Infrastructure.Masks;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Documents.Operations;

/// <summary>What creating one child document or folder takes and produces (ADR 1230 slice 4).</summary>
public sealed record DocumentChildCreateInput(
    Guid ParentId,
    string Name,
    Guid? MaskId = null,
    string? FolderMask = null,
    Guid? MaskVersionId = null,
    IReadOnlyList<DocumentMetadataController.SetFieldValueGroup>? Fields = null,
    string? IdSlug = null,
    Guid? ProposedId = null,
    bool EnqueueIndex = true,
    bool AllowItemMask = false);

public sealed record DocumentChildCreateResult(
    Guid DocumentId, string Name, bool Existing, bool IdReassigned, Guid ConcurrencyToken);

/// <summary>A validated, unsaved child ready for <see cref="DocumentChildCreationOperation.PersistAsync"/>.</summary>
internal sealed record PreparedChild(
    Document? Child,
    Guid TenantId,
    Guid? ParentPersonalRootOwnerId,
    Guid FolderMaskId,
    Guid? ParentScope,
    bool IdReassigned,
    bool Existing,
    string ExistingName);

/// <summary>
/// The shared child-document/folder creation operation (ADR 1230 slice 4): the online
/// <c>POST …/children</c> and offline write-back both validate masks, containment, rights and identity, write
/// the document, seed its audience, queue indexing and record the audit event in one implementation.
/// </summary>
public sealed class DocumentChildCreationOperation(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    IMaskContainmentProvider containment,
    IndexDataWriter indexData,
    ContentAudience audience,
    IDocumentIndexQueue queue,
    IAuditRecorder audit)
{
    // Compatibility aliases for callers naming a folder kind by slug; retained from the online controller.
    private static readonly Dictionary<string, Guid> CreatableFolderMasks = new(StringComparer.OrdinalIgnoreCase)
    {
        ["folder"] = WellKnownMaskIds.Folder,
        ["calendar"] = WellKnownMaskIds.Calendar,
        ["addressbook"] = WellKnownMaskIds.Addressbook,
        ["notebook"] = WellKnownMaskIds.Notebook,
        ["notes"] = WellKnownMaskIds.Notebook,
        ["section"] = WellKnownMaskIds.NotebookSection,
    };

    public async Task<DocumentChildCreateResult> CreateAsync(
        DocumentChildCreateInput input, AuditOfflineOrigin? origin, CancellationToken cancellationToken)
    {
        var prepared = await PrepareAsync(input, cancellationToken);
        if (prepared.Existing)
        {
            return new DocumentChildCreateResult(prepared.Child!.Id, prepared.ExistingName, Existing: true, IdReassigned: false, Guid.Empty);
        }

        return await PersistAsync(prepared, input, origin, stage: null, cancellationToken);
    }

    /// <summary>
    /// Validates a child create and builds the entity without writing it; shared by the online create and the
    /// combined upload start so both enforce the same masks, containment and rights.
    /// </summary>
    internal async Task<PreparedChild> PrepareAsync(DocumentChildCreateInput input, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        var parent = await dbContext.Documents
            .Where(d => d.Id == input.ParentId)
            .Select(d => new
            {
                d.TenantId,
                d.ParentId,
                d.BreaksInheritance,
                d.PersonalRootOwnerId,
                d.SensitivityLabelId,
                d.MaskVersionId,
            })
            .SingleOrDefaultAsync(cancellationToken);
        if (parent is null)
        {
            throw DocumentNotFoundException.NotFound();
        }

        // The row above already carries every fact the rights check and the scope walk need; priming the
        // request memo saves asking for the parent again there (#3110).
        DocumentLookup.Prime(dbContext, new DocumentFacts(
            input.ParentId, parent.ParentId, parent.BreaksInheritance, parent.PersonalRootOwnerId,
            parent.SensitivityLabelId, parent.MaskVersionId));

        // The parent's mask, read once through the shared memo instead of four separate direct queries (#3110).
        var parentMaskId = parent.MaskVersionId == Guid.Empty
            ? null
            : (await MaskLookup.GetForVersionAsync(dbContext, parent.MaskVersionId, cancellationToken))?.MaskId;

        var requestedMaskId = input.MaskId;
        var folderMaskRequested = requestedMaskId is not null
            || input.FolderMask is { Length: > 0 }
            || input.MaskVersionId is not null;
        if (requestedMaskId is null && input.FolderMask is not { Length: > 0 } && input.MaskVersionId is { } maskVersionId)
        {
            requestedMaskId = await dbContext.MaskVersions.IgnoreQueryFilters(["TenantFilter"])
                .Where(v => v.TenantId == parent.TenantId && v.Id == maskVersionId)
                .Select(v => (Guid?)v.MaskId)
                .SingleOrDefaultAsync(cancellationToken);
            if (requestedMaskId is null)
            {
                throw new InvalidFolderMaskException(maskVersionId.ToString());
            }
        }

        // A password entry has its store's own door, which carries ADR 0982's rule (#1931): refused here whether
        // named or implied — an unnamed item in a store or password folder is an entry-to-be. Folders there are
        // still made here.
        var unnamed = requestedMaskId is null && input.FolderMask is not { Length: > 0 };
        if (requestedMaskId == WellKnownMaskIds.PasswordEntry
            || (unnamed && parentMaskId is { } passwordParent
                && (passwordParent == WellKnownMaskIds.PasswordStore || passwordParent == WellKnownMaskIds.PasswordFolder)))
        {
            throw new PasswordEntryUsesItsStoreException();
        }

        // A CI/CD secret likewise (ADR 1084).
        if (requestedMaskId == WellKnownMaskIds.CiCdSecret
            || (unnamed && parentMaskId is { } cicdParent
                && (cicdParent == WellKnownMaskIds.CiCdStore || cicdParent == WellKnownMaskIds.CiCdFolder)))
        {
            throw new CiCdSecretUsesItsStoreException();
        }

        var rules = await containment.ForAsync(dbContext, parent.TenantId, cancellationToken);
        var folderMaskId = WellKnownMaskIds.Folder;
        if (requestedMaskId is { } requested)
        {
            var sealedAndUnconfined = WellKnownMaskIds.SealedContentMasks.ContainsKey(requested)
                && !WellKnownMaskIds.AdmittingFolders.ContainsKey(requested);
            // Offline write-back creates a Note as a new document in its typed folder (mobile #532): the Note mask is an
            // item mask, admitted only by the typed folder rules that list it, and only from the sync applier's flag.
            var admittedNote = input.AllowItemMask && requested == WellKnownMaskIds.Note
                && parentMaskId is { } typedParent
                && WellKnownMaskIds.TypedFolderRules.Any(r => r.FolderMaskId == typedParent && r.Admits.Any(a => a.MaskId == requested));
            if (!rules.IsUserCreatable(requested) || !(rules.IsFolderMask(requested) || sealedAndUnconfined || admittedNote))
            {
                throw new InvalidFolderMaskException(requested.ToString());
            }

            folderMaskId = requested;
        }
        else if (input.FolderMask is { Length: > 0 } requestedFolderMask
            && !CreatableFolderMasks.TryGetValue(requestedFolderMask, out folderMaskId))
        {
            throw new InvalidFolderMaskException(requestedFolderMask);
        }

        // Is the PARENT a typed folder (Notebook / Section / Addressbook / Calendar)?
        var parentRule = parentMaskId is { } typedFolderId
            ? WellKnownMaskIds.TypedFolderRules.FirstOrDefault(r => r.FolderMaskId == typedFolderId)
            : null;

        // …and a MODULE's exclusive folder is one too.
        var parentExclusive = parentRule is not null || (parentMaskId is { } exclusiveId && rules.IsExclusiveFolder(exclusiveId));

        var admittedFolder = folderMaskRequested
            && (parentRule?.Admits.Any(a => a.MaskId == folderMaskId) == true
                || (parentMaskId is { } admittingId && rules.AdmittedBy(admittingId).Contains(folderMaskId)));

        var requestedLabel = input.FolderMask ?? requestedMaskId?.ToString() ?? input.MaskVersionId?.ToString() ?? input.Name;
        if (parentRule is { } rule && folderMaskRequested && !admittedFolder)
        {
            throw new TypedFolderContainmentException(
                $"A {rule.FolderName} holds only {rule.AdmittedNames} — '{input.FolderMask ?? requestedLabel}' cannot live there.");
        }

        // A named folder a module's exclusive folder does not admit is refused too, never quietly made an item.
        if (parentExclusive && folderMaskRequested && !admittedFolder)
        {
            throw new TypedFolderContainmentException(
                $"'{input.Name}' cannot be created here: this folder holds only the kinds it declares.");
        }

        var rights = await access.GetCallerRightsAsync(input.ParentId, cancellationToken);
        if (!rights.CanCreateSubItems)
        {
            throw new DocumentAccessDeniedException("create children in");
        }

        // The rights check just resolved the parent's governing scope (unless a tenant-admin bypass answered
        // without one). A new child inherits that scope — BreaksInheritance is false and it has no ACL of its own —
        // so carry it across the saves below for the listing row the controller returns (#3107).
        var parentScopeKnown = AclScopeLookup.TryGetCached(dbContext, input.ParentId, out var parentScope);
        Guid? inheritedScope = parentScopeKnown ? parentScope : null;

        var (createdByUserId, createdByServiceAccountId) = access.GetCallerIdentity();

        var id = Guid.NewGuid();
        var idReassigned = false;
        if (input.IdSlug is { } requestedSlug)
        {
            var slug = requestedSlug.Trim();
            if (slug.Length is 0 or > 200)
            {
                throw new InvalidDocumentIdSlugException();
            }

            id = CallerDocumentIds.For(parent.TenantId, slug);
            if (await dbContext.Documents.Where(d => d.Id == id).Select(d => d.Name).SingleOrDefaultAsync(cancellationToken) is { } existingName)
            {
                return new PreparedChild(
                    new Document { Id = id, Name = existingName }, parent.TenantId, parent.PersonalRootOwnerId,
                    folderMaskId, ParentScope: null, IdReassigned: false, Existing: true, ExistingName: existingName);
            }
        }
        else if (input.ProposedId is { } proposed && proposed != Guid.Empty)
        {
            id = proposed;
            if (await dbContext.Documents.IgnoreQueryFilters(["TenantFilter"]).AnyAsync(d => d.Id == id, cancellationToken))
            {
                id = Guid.NewGuid();
                idReassigned = true;
            }
        }

        var childMaskVersionId = parentExclusive && !admittedFolder
            ? Guid.Empty
            : rules.CurrentVersionIdOf(folderMaskId)
                ?? await FolderMask.CurrentVersionIdAsync(dbContext, parent.TenantId, folderMaskId, cancellationToken)
                ?? await FolderMask.CurrentVersionIdAsync(dbContext, cancellationToken)
                ?? Guid.Empty;
        var child = new Document
        {
            Id = id,
            TenantId = parent.TenantId,
            ParentId = input.ParentId,
            Name = input.Name,
            MaskVersionId = childMaskVersionId,
            CreatedByUserId = createdByUserId,
            CreatedByServiceAccountId = createdByServiceAccountId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        return new PreparedChild(child, parent.TenantId, parent.PersonalRootOwnerId, folderMaskId, inheritedScope, idReassigned, Existing: false, ExistingName: input.Name);
    }

    /// <summary>
    /// Persists a prepared child and its side effects in ONE transaction, optionally letting a caller stage a
    /// companion row (the pending version of a combined upload start) in the same save.
    /// </summary>
    internal async Task<DocumentChildCreateResult> PersistAsync(
        PreparedChild prepared,
        DocumentChildCreateInput input,
        AuditOfflineOrigin? origin,
        Func<Document, CancellationToken, Task>? stage,
        CancellationToken cancellationToken)
    {
        var child = prepared.Child ?? throw new InvalidOperationException("A prepared child with no entity cannot be persisted.");

        // ONE transaction for one user action (ADR 0794): the document, the search-index outbox row and the
        // audit event commit together instead of three separate commits (post-2026-12-29 rehearsal analysis,
        // #3110). Owned only when nothing is already in flight — an offline write-back batch or module context
        // may own one, and the queue/audit saves join it.
        var ownedTransaction = dbContext.Database.CurrentTransaction is null
            ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
            : null;
        await using var transaction = ownedTransaction;

        dbContext.Documents.Add(child);
        if (ContentAudience.DeclaredBy(prepared.FolderMaskId) is not null)
        {
            await audience.SeedForNewAsync(child.Id, prepared.TenantId, input.ParentId, prepared.ParentPersonalRootOwnerId, child.CreatedByUserId, cancellationToken);
        }

        if (input.Fields is { Count: > 0 } fields)
        {
            await indexData.ApplyAsync(child, fields, confirmDuplicateClaims: false, cancellationToken);
        }

        if (stage is not null)
        {
            await stage(child, cancellationToken);
        }

        try
        {
            await dbContext.SaveTranslatingContainmentAsync(cancellationToken);
        }
        catch (DocumentNameNotUniqueException)
        {
            throw DocumentNameConflictException.OnSameParent();
        }

        if (input.EnqueueIndex)
        {
            await queue.EnqueueAsync(child.Id, cancellationToken);
        }

        await audit.RecordAsync(AuditActions.DocumentCreated, "Document", child.Id, child.Name,
            cancellationToken: cancellationToken, offlineOrigin: origin);
        if (ownedTransaction is not null)
        {
            await ownedTransaction.CommitAsync(cancellationToken);
        }

        if (prepared.ParentScope is { } inheritedScope)
        {
            AclScopeLookup.Prime(dbContext, child.Id, inheritedScope);
        }

        return new DocumentChildCreateResult(child.Id, child.Name, Existing: false, IdReassigned: prepared.IdReassigned, child.ConcurrencyToken);
    }
}
