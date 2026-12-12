using Alcifra.ApiClient.PasswordStore;
using Alcifra.Presentation;

namespace Alcifra.ApiClient.CiCd;

/// <summary>
/// A CI/CD secret met as a DOCUMENT (#287, ADR 1084): which listing row is a secret and which folder is the store it
/// belongs to, and the way from a tree or copy row to the entry's own resource. Shared by every client so the
/// resolution cannot diverge — the desktop's tree click and the phone's screens use this, never a composed address
/// (ADR 0543).
/// </summary>
/// <remarks>
/// A store's secrets are not among what its folder keeps ADDRESSABLE as entries: the tree lists DOCUMENTS, whose
/// resources carry no store-entry shape. The entry resource is reached through the store's flat
/// <c>descendants</c> listing (ADR 1144's folders), found by the document's id — a secret filed in a folder resolves
/// exactly like one at the root. Handing a document's href straight to the entry parser is what threw
/// <c>KeyNotFoundException</c> in the desktop (#2702): a document lacks storeId/eTag/canEdit.
/// </remarks>
public static class CiCdDocuments
{
    /// <summary>The store row <paramref name="storeId"/> is, as the caller's own list shows it; null when it is not one they can read.</summary>
    public static async Task<PasswordFolderInfo?> StoreOfAsync(CiCdStoreClient client, Guid storeId, CancellationToken cancellationToken = default) =>
        (await client.ListStoresAsync(cancellationToken)).FirstOrDefault(s => s.Id == storeId) is { } summary
            ? await client.GetStoreAsync(summary.Href, cancellationToken)
            : null;

    /// <summary>
    /// The FOLDER resource the DOCUMENT <paramref name="documentId"/> is — the store itself or a folder inside it —
    /// resolved the same way an entry is: through the store's flat descendants listing, found by id. A folder is not
    /// in the store-summary list, and a folder's DOCUMENT href is not a store-folder resource; handing it to the
    /// folder parser threw <c>KeyNotFoundException</c> on save (the owner's crash, 2026-12-12 — #2702's lesson, one
    /// door over). Null when no store the caller reads holds it.
    /// </summary>
    public static async Task<PasswordFolderInfo?> FolderOfAsync(
        CiCdStoreClient client, Guid documentId, CancellationToken cancellationToken = default)
    {
        foreach (var summary in await client.ListStoresAsync(cancellationToken))
        {
            var store = await client.GetStoreAsync(summary.Href, cancellationToken);
            if (store.Id == documentId)
            {
                return store;
            }

            if (store.Links.Href("descendants") is not { } descendants)
            {
                continue; // a server from before the descendants listing (#2663) has no nested folders to address
            }

            if ((await client.Store.AllDescendantsAsync(descendants, cancellationToken))
                .FirstOrDefault(r => r.IsFolder && r.Id == documentId) is { } row)
            {
                return await client.Store.GetFolderAsync(row.Href, cancellationToken);
            }
        }

        return null;
    }

    /// <summary>
    /// The entry the DOCUMENT <paramref name="documentId"/> is, with its store: the store's descendants listing carries
    /// every folder and entry in one flat walk (they are few), and each row its own resource address. Null when no
    /// store the caller reads holds it.
    /// </summary>
    public static async Task<(PasswordFolderInfo Store, PasswordEntryInfo Entry)?> EntryOfAsync(
        CiCdStoreClient client, Guid documentId, CancellationToken cancellationToken = default)
    {
        foreach (var summary in await client.ListStoresAsync(cancellationToken))
        {
            var store = await client.GetStoreAsync(summary.Href, cancellationToken);
            if (store.Links.Href("descendants") is not { } descendants)
            {
                continue; // a server from before the descendants listing (#2663) cannot address a nested secret
            }

            if ((await client.Store.AllDescendantsAsync(descendants, cancellationToken))
                .FirstOrDefault(r => !r.IsFolder && r.Id == documentId) is { } row)
            {
                return (store, await client.GetEntryAsync(row.Href, cancellationToken));
            }
        }

        return null;
    }
}
