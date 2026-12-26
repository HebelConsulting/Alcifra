using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Infrastructure.Storage;

namespace Alcifra.Api.PasswordStores;

/// <summary>
/// Builds the password store's resources with their rels and capability flags (ADRs 0543/0719, 0964), so the three
/// controllers that answer with them advertise the same affordances for the same rights.
/// </summary>
public sealed class PasswordStoreResourceBuilder(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    PasswordStoreTree tree,
    PasswordStoreReaders readers,
    PasswordStoreSealing sealing,
    PasswordEntryCreation entryCreation,
    IObjectStorageClient storage,
    OmittableLinks omittable,
    Alcifra.Api.Audience.ContentAudience audience,
    ICurrentUserAccessor currentUser,
    IAuditRecorder audit)
{
    private static readonly TimeSpan ContentLinkExpiry = TimeSpan.FromMinutes(15);

    public static string FolderHref(Guid id) => $"/api/password-folders/{id}";

    public static string EntryHref(Guid id) => $"/api/password-entries/{id}";

    public static string StoreHref(Guid storeId, string sub) => $"/api/password-stores/{storeId}/{sub}";

    public static string Tag(Guid token) => $"\"{token}\"";

    /// <summary>A store or a folder with its contents, the store's re-seal state and the rels its rights allow.</summary>
    public async Task<PasswordFolderResource> FolderAsync(PasswordItem folder, CancellationToken cancellationToken)
    {
        var rights = await access.GetCallerRightsAsync(folder.Id, cancellationToken);
        var children = await tree.ChildrenAsync(folder, cancellationToken);
        var childRights = await access.GetCallerRightsForManyAsync([.. children.Select(c => c.Id)], cancellationToken);
        // One query for the autofill index of every row in the folder (ADR 0973): the sheet a client shows lists
        // entries and their sites without opening any of them.
        var index = await PasswordIndexValues.LoadAsync(dbContext, [.. children.Select(c => c.Id)], cancellationToken);
        var cicd = await CiCdIndexValues.LoadAsync(dbContext, [.. children.Select(c => c.Id)], cancellationToken);
        var store = folder.Kind == PasswordItemKind.Store ? folder : await tree.FindAsync(folder.StoreId, cancellationToken) ?? folder;
        var state = await sealing.StateAsync(store, cancellationToken);
        var needsReseal = state.EntriesNeedingReseal.Count > 0;
        // Entries are offered only where what is saved can be sealed honestly (ADR 0982); folders are not sealed.
        var entriesUnavailable = rights.CanCreateSubItems ? await entryCreation.UnavailableReasonAsync(folder.StoreId, cancellationToken) : null;

        // A store reads as it does in the store list (ADR 0619); a folder sits inside a store and keeps its own name.
        var parent = folder.Kind == PasswordItemKind.Store && folder.ParentId is { } storeParent
            ? await dbContext.Documents.Where(d => d.Id == storeParent)
                .Select(d => new { d.Name, IsPersonalRoot = d.PersonalOfUserId != null })
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        var parentName = parent?.Name;

        var resource = new PasswordFolderResource
        {
            Id = folder.Id,
            Name = folder.Name,
            ParentName = parentName,
            PersonalKind = folder.Kind == PasswordItemKind.Store && folder.Family.StoreMask == WellKnownMaskIds.PasswordStore
                ? PersonalKindRule.For(folder.Family.StoreMask, parent?.IsPersonalRoot ?? false, parentMaskId: null)
                : null,
            DisplayName = ParentQualifiedName.For(parentName, folder.Name),
            Kind = folder.Kind == PasswordItemKind.Store ? "store" : "folder",
            StoreKind = KindName(folder.Family),
            StoreId = folder.StoreId,
            IsPersonal = IsPersonal(folder),
            ETag = Tag(folder.ConcurrencyToken),
            NeedsReseal = needsReseal,
            UrgentReseal = state.Urgent,
            EntriesNeedingReseal = state.EntriesNeedingReseal.Count,
            ReaderCertificateCount = (await readers.CertificatesAsync(folder.StoreId, cancellationToken)).Count,
            NewEntryUnavailableReason = entriesUnavailable,
            Items =
            [
                .. children
                    .Where(c => childRights.TryGetValue(c.Id, out var r) && r.CanSee)
                    .Select(c => Row(c, childRights[c.Id], index.GetValueOrDefault(c.Id), cicd.GetValueOrDefault(c.Id))),
            ],
        };

        resource.Links.Add(new Link("self", FolderHref(folder.Id), "GET"));
        resource.Links.Add(new Link("document", $"/api/documents/{folder.Id}", "GET"));
        resource.Links.Add(new Link("password-store-recipients", StoreHref(folder.StoreId, "recipients"), "GET"));
        // Who the store is encrypted for and who may change that (ADR 0983): declared on the store, for everything beneath.
        resource.Links.Add(new Link("audience", $"/api/documents/{folder.StoreId}/audience", "GET"));
        // The flat, paginated tree beneath this store or folder (ADR 0207): one listing for completion and search,
        // rather than one request per folder (apass, 2026-10-25).
        resource.Links.Add(new Link("descendants", $"{FolderHref(folder.Id)}/descendants", "GET"));
        if (folder.Kind == PasswordItemKind.Folder)
        {
            resource.Links.Add(new Link("store", FolderHref(folder.StoreId), "GET"));
            if (folder.ParentId is { } parentId)
            {
                resource.Links.Add(new Link("parent", FolderHref(parentId), "GET"));
            }
        }

        if (rights.CanCreateSubItems)
        {
            if (entriesUnavailable is null)
            {
                resource.Links.Add(new Link("password-entries", $"{FolderHref(folder.Id)}/entries", "POST"));
            }

            // A flat store (the CI/CD Store, ADR 1084) has no folders to make.
            if (folder.Family.FolderMask is not null)
            {
                resource.Links.Add(new Link("password-folders", $"{FolderHref(folder.Id)}/folders", "POST"));
            }
        }

        if (needsReseal && (await access.GetCallerRightsAsync(folder.StoreId, cancellationToken)).CanEditContent)
        {
            resource.Links.Add(new Link("reseal", StoreHref(folder.StoreId, "reseal"), "GET"));
        }

        return resource;
    }

    /// <summary>One entry, with its content link (a presigned read of the sealed bytes) while the caller may read it.</summary>
    public async Task<PasswordEntryResource> EntryAsync(PasswordItem entry, CancellationToken cancellationToken)
    {
        var rights = await access.GetCallerRightsAsync(entry.Id, cancellationToken);
        var version = await CurrentVersion.ResolveAsync(dbContext.DocumentVersions, entry.Id, entry.CurrentVersionId, cancellationToken);
        var certificates = await readers.CertificatesAsync(entry.StoreId, cancellationToken);
        var index = (await PasswordIndexValues.LoadAsync(dbContext, [entry.Id], cancellationToken)).GetValueOrDefault(entry.Id);
        var cicd = (await CiCdIndexValues.LoadAsync(dbContext, [entry.Id], cancellationToken)).GetValueOrDefault(entry.Id);

        var resource = new PasswordEntryResource
        {
            Id = entry.Id,
            Name = entry.Name,
            StoreKind = KindName(entry.Family),
            CiCd = cicd,
            StoreId = entry.StoreId,
            ParentId = entry.ParentId ?? entry.StoreId,
            CurrentVersionId = version?.Id,
            VersionNumber = version?.VersionNumber,
            ETag = Tag(entry.ConcurrencyToken),
            NeedsReseal = await sealing.NeedsResealAsync(entry, certificates, cancellationToken),
            ExposedSince = (await PasswordEntryHistory.ExposedSinceAsync(dbContext, entry.Id, cancellationToken))?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            Site = index?.Site,
            UserName = index?.UserName,
            App = index?.App,
            HasCode = index?.HasCode ?? false,
            PasskeySite = index?.PasskeySite,
            PasskeyId = index?.PasskeyId,
            PasskeyUserHandle = index?.PasskeyUserHandle,
            CanEdit = rights.CanEditContent,
            CanRename = rights.CanEditIndexData,
            CanDelete = rights.CanDelete,
            CanMove = rights.CanMove,
        };

        resource.Links.Add(new Link("self", EntryHref(entry.Id), "GET"));
        resource.Links.Add(new Link("document", $"/api/documents/{entry.Id}", "GET"));
        resource.Links.Add(new Link("parent", FolderHref(resource.ParentId), "GET"));
        resource.Links.Add(new Link("store", FolderHref(entry.StoreId), "GET"));
        resource.Links.Add(new Link("password-store-recipients", StoreHref(entry.StoreId, "recipients"), "GET"));

        // The sealed bytes as stored, typed as opaque bytes so no client's content funnel mistakes them for a
        // strict-tier S/MIME delivery: the password store client opens them itself (ADR 0964). Only to a member of the
        // store's effective audience (ADR 0983): somebody removed from it can no longer fetch even what was once sealed
        // to them, from the moment the audience changed — before the re-seal has caught up.
        if (rights.CanReadContent && version is not null
            && await audience.RootOfAsync(entry.StoreId, cancellationToken) is { } root
            && await audience.IsMemberAsync(root, currentUser.UserId, cancellationToken)
            && await omittable.OrOmittedAsync(
                storage.GetPresignedPreviewUrlAsync(version.ObjectKey, ContentLinkExpiry, $"{entry.Name}.p7m", "application/octet-stream", cancellationToken),
                "content") is { } content)
        {
            resource.Links.Add(new Link("content", content.ToString(), "GET"));

            // The one point the server sees a CI/CD secret's sealed values leave (ADR 1084): the bytes come from storage, so
            // handing out their address is the delivery. Recorded by entry, never with anything of the content.
            if (entry.Family == SealedStoreFamily.CiCd)
            {
                await audit.RecordAsync(Controllers.AuditActions.CiCdSecretRead, "Document", entry.Id, entry.Name, cancellationToken: cancellationToken);

                // Where the client says what it did with a value it opened: revealed, or applied to a target.
                resource.Links.Add(new Link("cicd-report", $"{EntryHref(entry.Id)}/cicd-reports", "POST"));
            }
        }

        if (rights.CanEditContent)
        {
            resource.Links.Add(new Link("versions", $"/api/documents/{entry.Id}/versions", "POST"));
        }

        if (rights.CanMove)
        {
            resource.Links.Add(new Link("move", $"/api/documents/{entry.Id}/parent", "PUT"));
        }

        return resource;
    }

    private PasswordItemResource Row(PasswordItem item, EffectiveRights rights, PasswordIndexValues? index, CiCdIndex? cicd)
    {
        var row = new PasswordItemResource
        {
            Id = item.Id,
            Name = item.Name,
            Kind = item.Kind == PasswordItemKind.Folder ? "folder" : "entry",
            StoreKind = KindName(item.Family),
            CiCd = cicd,
            ETag = Tag(item.ConcurrencyToken),
            // An entry's autofill index (ADR 0973); a folder has none.
            Site = item.Kind == PasswordItemKind.Entry ? index?.Site : null,
            UserName = item.Kind == PasswordItemKind.Entry ? index?.UserName : null,
            App = item.Kind == PasswordItemKind.Entry ? index?.App : null,
            HasCode = item.Kind == PasswordItemKind.Entry && (index?.HasCode ?? false),
            PasskeySite = item.Kind == PasswordItemKind.Entry ? index?.PasskeySite : null,
            PasskeyId = item.Kind == PasswordItemKind.Entry ? index?.PasskeyId : null,
            PasskeyUserHandle = item.Kind == PasswordItemKind.Entry ? index?.PasskeyUserHandle : null,
            CanEdit = rights.CanEditContent,
            CanRename = rights.CanEditIndexData,
            CanDelete = rights.CanDelete,
            CanMove = rights.CanMove,
        };

        // `document` serves the rename (PUT) and the delete (DELETE) as well, under the flags (ADR 0719).
        row.Links.Add(new Link("self", item.Kind == PasswordItemKind.Folder ? FolderHref(item.Id) : EntryHref(item.Id), "GET"));
        row.Links.Add(new Link("document", $"/api/documents/{item.Id}", "GET"));
        if (rights.CanMove)
        {
            row.Links.Add(new Link("move", $"/api/documents/{item.Id}/parent", "PUT"));
        }

        return row;
    }

    /// <summary>The family's wire name (ADR 1084), which clients read to tell the two kinds of store apart.</summary>
    public static string KindName(SealedStoreFamily family) => family == SealedStoreFamily.CiCd ? "cicd" : "password";

    private bool IsPersonal(PasswordItem item) => item.PersonalRootOwnerId is { } owner && owner == currentUser.UserId;
}
