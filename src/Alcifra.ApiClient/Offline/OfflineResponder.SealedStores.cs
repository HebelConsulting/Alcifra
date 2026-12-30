using Alcifra.ApiClient.CiCd;

namespace Alcifra.ApiClient.Offline;

// The sealed stores an offline archive carries — passwords (ADR 0964) and CI/CD secrets (ADR 1084) — served read-only
// in the shared clients' shapes with their content kept as it arrived; extracted from OfflineResponder to keep that
// class under the 1000-line ceiling.
public sealed partial class OfflineResponder
{
    // The two sealed store families (ADRs 0964, 1084): a store/folder/secret tree whose entry content travels as a
    // CMS envelope, kept AS IT ARRIVED (ADR 0931). The client's own opener decrypts it with the user's key, offline as
    // online. Read-only: every capability is false and no write rel rides, so the client hides the affordances
    // (ADR 0543); re-sealing and audience changes need the server, and "needs re-seal" is never claimed from a copy
    // whose envelopes are deliberately not compared. What differs between the families is declared once here.
    private sealed record SealedStoreShape(
        string StoreMask, string FolderMask, string EntryMask,
        string RootRel, string ListPath, string FolderBase, string EntryBase,
        string Kind, bool CarriesCiCdIndex);

    private static readonly SealedStoreShape PasswordShape = new(
        "Password Store", "Password Folder", "Password Entry",
        "passwordStores", "/offline/password-stores", "/offline/password-folders", "/offline/password-entries",
        "password", CarriesCiCdIndex: false);

    private static readonly SealedStoreShape CiCdShape = new(
        CiCdMasks.StoreMaskName, CiCdMasks.FolderMaskName, CiCdMasks.SecretMaskName,
        "cicdStores", "/offline/cicd-stores", "/offline/cicd-folders", "/offline/cicd-entries",
        "cicd", CarriesCiCdIndex: true);

    private static readonly SealedStoreShape[] SealedStoreShapes = [PasswordShape, CiCdShape];

    private bool WearsMask(Guid id, string mask) => archive.Document(id) is { } d && archive.MaskName(d) == mask;

    private bool DescendsFrom(Guid id, Guid ancestor)
    {
        for (var at = archive.Document(id)?.ParentId; at is { } parent; at = archive.Document(parent)?.ParentId)
        {
            if (parent == ancestor)
            {
                return true;
            }
        }

        return false;
    }

    // The store a folder or entry belongs to: the nearest ancestor wearing the shape's store mask. Null off its tree.
    private Guid? StoreOf(SealedStoreShape shape, Guid id)
    {
        for (var at = archive.Document(id)?.ParentId; at is { } parent; at = archive.Document(parent)?.ParentId)
        {
            if (WearsMask(parent, shape.StoreMask))
            {
                return parent;
            }
        }

        return null;
    }

    private bool IsPersonalStore(Guid storeId) => archive.PersonalRoot is { } personal && DescendsFrom(storeId, personal);

    private HttpResponseMessage SealedStores(SealedStoreShape shape)
    {
        var stores = archive.AllDocuments()
            .Where(d => archive.MaskName(d) == shape.StoreMask)
            .OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        return Json(new
        {
            stores = stores.Select(s => new
            {
                id = s.Id,
                name = s.Name,
                displayName = s.Name,
                isPersonal = IsPersonalStore(s.Id),
                links = new[] { Link("self", $"{shape.FolderBase}/{s.Id}") },
            }),
            links = new[] { Link("self", shape.ListPath) },
        });
    }

    private HttpResponseMessage SealedStoreFolder(SealedStoreShape shape, Guid id)
    {
        if (archive.Document(id) is not { } folder)
        {
            return NotFound();
        }

        var isStore = archive.MaskName(folder) == shape.StoreMask;
        if (!isStore && archive.MaskName(folder) != shape.FolderMask)
        {
            return NotFound();
        }

        if ((isStore ? id : StoreOf(shape, id)) is not { } storeId)
        {
            return NotFound();
        }

        var links = new List<object> { Link("self", $"{shape.FolderBase}/{id}") };
        if (!isStore)
        {
            links.Add(Link("store", $"{shape.FolderBase}/{storeId}"));
        }

        links.Add(Link("descendants", $"{shape.FolderBase}/{id}/descendants"));
        return Json(new
        {
            id,
            name = folder.Name,
            kind = isStore ? "store" : "folder",
            storeId,
            isPersonal = IsPersonalStore(storeId),
            // A copy never compares envelopes: re-seal state needs the server, and no writes are offered offline (ADR 0543).
            needsReseal = false,
            urgentReseal = false,
            readerCertificateCount = 0,
            eTag = folder.Id.ToString(),
            canEdit = false,
            canRename = false,
            canDelete = false,
            canMove = false,
            canCreateEntries = false,
            canCreateChildren = false,
            items = archive.Children(id)
                .Where(c =>
                {
                    var mask = archive.MaskName(c);
                    return mask == shape.FolderMask || mask == shape.EntryMask;
                })
                .OrderByDescending(c => archive.MaskName(c) == shape.FolderMask)
                .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(c => SealedStoreItem(shape, c)),
            links,
        });
    }

    private object SealedStoreItem(SealedStoreShape shape, OfflineArchive.ArchivedDocument d)
    {
        var folder = archive.MaskName(d) == shape.FolderMask;
        var item = new Dictionary<string, object?>
        {
            ["id"] = d.Id,
            ["name"] = d.Name,
            ["kind"] = folder ? "folder" : "entry",
            ["eTag"] = d.Id.ToString(),
            ["canEdit"] = false,
            ["canRename"] = false,
            ["canDelete"] = false,
            ["canMove"] = false,
            ["links"] = new[] { Link("self", folder ? $"{shape.FolderBase}/{d.Id}" : $"{shape.EntryBase}/{d.Id}") },
        };
        if (!folder && shape.CarriesCiCdIndex)
        {
            item["ciCd"] = CiCdIndexOf(d.Id);
        }

        return item;
    }

    private HttpResponseMessage SealedStoreEntry(SealedStoreShape shape, Guid id)
    {
        if (archive.Document(id) is not { ParentId: { } parentId } entry
            || archive.MaskName(entry) != shape.EntryMask
            || StoreOf(shape, id) is not { } storeId)
        {
            return NotFound();
        }

        var current = archive.Versions(id).FirstOrDefault();
        var links = new List<object>
        {
            Link("self", $"{shape.EntryBase}/{id}"),
            Link("document", $"/offline/documents/{id}"),
            Link("parent", $"{shape.FolderBase}/{parentId}"),
            Link("store", $"{shape.FolderBase}/{storeId}"),
        };
        if (current is not null)
        {
            // The stored bytes exactly as the server filed them — a CMS envelope it was sealed to the audience in — and
            // the client's opener asks for the user's key when it opens them (ADRs 0964/1084, ADR 0931).
            links.Add(Link("content", $"/offline/blobs/{current.Sha256}{current.FileExtension}"));
        }

        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["name"] = entry.Name,
            ["storeId"] = storeId,
            ["parentId"] = parentId,
            ["versionNumber"] = current?.Number,
            ["eTag"] = id.ToString(),
            ["needsReseal"] = false,
            ["canEdit"] = false,
            ["canRename"] = false,
            ["canDelete"] = false,
            ["canMove"] = false,
            ["storeKind"] = shape.Kind,
            ["links"] = links,
        };
        if (shape.CarriesCiCdIndex)
        {
            payload["ciCd"] = CiCdIndexOf(id);
        }

        return Json(payload);
    }

    private HttpResponseMessage SealedStoreDescendants(SealedStoreShape shape, Guid id)
    {
        if (archive.Document(id) is not { } folder)
        {
            return NotFound();
        }

        var mask = archive.MaskName(folder);
        if (mask != shape.StoreMask && mask != shape.FolderMask)
        {
            return NotFound();
        }

        var items = SealedStoreDescendantsOf(shape, id)
            .Select(d =>
            {
                var isFolder = archive.MaskName(d) == shape.FolderMask;
                return new
                {
                    id = d.Id,
                    name = d.Name,
                    kind = isFolder ? "folder" : "entry",
                    parentId = d.ParentId,
                    links = new[] { Link("self", isFolder ? $"{shape.FolderBase}/{d.Id}" : $"{shape.EntryBase}/{d.Id}") },
                };
            })
            .ToList();
        return Json(new
        {
            items,
            links = new[] { Link("self", $"{shape.FolderBase}/{id}/descendants") },
        });
    }

    private IEnumerable<OfflineArchive.ArchivedDocument> SealedStoreDescendantsOf(SealedStoreShape shape, Guid id)
    {
        foreach (var child in archive.Children(id))
        {
            var mask = archive.MaskName(child);
            if (mask == shape.EntryMask)
            {
                yield return child;
            }
            else if (mask == shape.FolderMask)
            {
                yield return child;
                foreach (var nested in SealedStoreDescendantsOf(shape, child.Id))
                {
                    yield return nested;
                }
            }
        }
    }

    // A CI/CD secret's plain index (ADR 1084): targets, key names and variables readable without the key, so the
    // preview can show them offline before the user opens the sealed values.
    private object CiCdIndexOf(Guid id)
    {
        IReadOnlyList<string> Values(string name) =>
            [.. archive.Fields(id)
                .Where(field => string.Equals(field.Name, name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(field => field.Values)];
        var current = archive.Versions(id).FirstOrDefault();
        return new
        {
            targets = Values("Targets"),
            secretKeys = Values("Secret keys"),
            fileKeys = Values("File keys"),
            variables = Values("Variables"),
            changedAt = current?.FiledAt,
        };
    }

}
