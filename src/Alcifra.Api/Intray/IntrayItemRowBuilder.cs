using Alcifra.Api.Controllers;
using Alcifra.Api.Hypermedia;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Intray;
using Alcifra.Infrastructure.Storage;
using IntraySource = Alcifra.Api.Intray.IntrayScopeResolver.IntraySource;

namespace Alcifra.Api.Intray;

/// <summary>
/// Builds an <see cref="IntrayItemResource"/> row — the shape the intray listing returns — from the storage
/// prefix, so the listing and every object operation that answers with a row share one construction (ADR 1280).
/// </summary>
/// <remarks>
/// The row is answered from the same prefix scan the listing does: presence of the staged-mask sidecar and the
/// signed marker, the object's size and last-modified, and the item's links. A single-row answer still scans the
/// prefix, because "does this item have a mask?" and "is it signed?" are facts of the prefix, not of the object.
/// </remarks>
public sealed class IntrayItemRowBuilder(IObjectStorageClient objectStorageClient, OmittableLinks omittable)
{
    /// <summary>Every visible item of one intray prefix, newest first — the listing's own order.</summary>
    public async Task<List<IntrayItemResource>> BuildListAsync(
        string prefix,
        IntraySource source,
        CancellationToken cancellationToken)
    {
        var objects = await objectStorageClient.ListObjectsAsync(prefix, cancellationToken);
        var names = objects
            .Select(o => o.Key[prefix.Length..])
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);

        var items = new List<IntrayItemResource>();
        foreach (var storageObject in objects.OrderByDescending(o => o.LastModified))
        {
            var name = storageObject.Key[prefix.Length..];
            if (!IsVisibleItem(name))
            {
                continue;
            }

            items.Add(await BuildRowAsync(prefix, name, storageObject.Size, storageObject.LastModified, names, source, cancellationToken));
        }

        return items;
    }

    /// <summary>The rows for the named items of one intray prefix, in the order given; absent items are skipped.</summary>
    public async Task<List<IntrayItemResource>> BuildRowsAsync(
        string prefix,
        IntraySource source,
        IReadOnlyCollection<string> wanted,
        CancellationToken cancellationToken)
    {
        var objects = await objectStorageClient.ListObjectsAsync(prefix, cancellationToken);
        var names = objects
            .Select(o => o.Key[prefix.Length..])
            .Where(n => !string.IsNullOrEmpty(n))
            .ToHashSet(StringComparer.Ordinal);
        var byName = objects
            .Where(o => IsVisibleItem(o.Key[prefix.Length..]))
            .GroupBy(o => o.Key[prefix.Length..], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var rows = new List<IntrayItemResource>();
        foreach (var name in wanted)
        {
            if (byName.TryGetValue(name, out var storageObject))
            {
                rows.Add(await BuildRowAsync(prefix, name, storageObject.Size, storageObject.LastModified, names, source, cancellationToken));
            }
        }

        return rows;
    }

    /// <summary>One item's row, or null when it is not in the prefix (or is a sidecar/derived artifact).</summary>
    public async Task<IntrayItemResource?> BuildRowAsync(
        string prefix,
        string name,
        IntraySource source,
        CancellationToken cancellationToken)
    {
        var rows = await BuildRowsAsync(prefix, source, [name], cancellationToken);
        return rows.Count > 0 ? rows[0] : null;
    }

    private async Task<IntrayItemResource> BuildRowAsync(
        string prefix,
        string name,
        long size,
        DateTimeOffset lastModified,
        HashSet<string> names,
        IntraySource source,
        CancellationToken cancellationToken)
    {
        // Dropped, not failed, when the item is encrypted and no service can unwrap it (ADR 0953): one such
        // item must not take the whole intray listing with it.
        var download = await omittable.OrOmittedAsync(
            objectStorageClient.GetPresignedDownloadUrlAsync(prefix + name, IntrayController.PresignedUrlExpiry, name, cancellationToken: cancellationToken),
            "download");

        return new IntrayItemResource
        {
            Name = name,
            GroupId = source.GroupId,
            GroupName = source.GroupName,
            UserId = source.UserId,
            UserName = source.UserName,
            Size = size,
            LastModified = lastModified,
            HasMask = names.Contains(SidecarName(name)),
            Signed = names.Contains(name + IntrayIngestPipeline.SignedSuffix),
            Links =
            [
                // Absent on a strict tenant (#1376) — the item still lists, with no plaintext door.
                .. download is null ? Array.Empty<Link>() : [new Link("download", download.ToString(), "GET")],
                new Link("preview", IntrayController.ItemHref(name, "preview", source.GroupId, source.UserId), "GET"),
                new Link("mask", IntrayController.ItemHref(name, "mask", source.GroupId, source.UserId), "GET"),
                new Link("file", IntrayController.ItemHref(name, "file", source.GroupId, source.UserId), "POST"),
                new Link("move", IntrayController.ItemHref(name, "parent", source.GroupId, source.UserId), "PUT"),
                new Link("self", IntrayController.ItemHref(name, "", source.GroupId, source.UserId), "DELETE"),
                // Page operations (ADR 0575) — advertised from the NAME, which is all a listing can afford
                // to know: reading every item's bytes to count pages would make opening the intray cost one
                // download per row. Whether split/sort can actually succeed is then the pages resource's
                // own answer.
                .. PageComposer.FormatOf(name) != PageComposer.PageFormat.None
                    ? new[] { new Link("pages", IntrayController.ItemHref(name, "pages", source.GroupId, source.UserId), "GET") }
                    : [],
            ],
        };
    }

    private static bool IsVisibleItem(string name) =>
        !string.IsNullOrEmpty(name) && !IntrayScopeResolver.IsMaskSidecar(name) && !IsDerivedArtifact(name);

    private static string SidecarName(string name) => name + IntrayPageService.MaskSidecarSuffix;

    // Preview renditions + the text-layout sidecar are cached next to the item (`<stem>.preview.*`,
    // `<stem>.textlayout.json` — ADR "Server-side preview renditions"/"Search hit overlay"). They must never
    // appear as intray items, and are swept when the item leaves the intray (ADR "Avoid inbox preview litter").
    private static bool IsDerivedArtifact(string name) =>
        name.Contains(".preview.", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".textlayout.json", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(IntrayIngestPipeline.MarkerSuffix, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(IntrayIngestPipeline.SignedSuffix, StringComparison.OrdinalIgnoreCase);
}
