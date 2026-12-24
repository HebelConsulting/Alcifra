using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Keeps what the user saw online in the profile's copy (Mobile #5): a document when it was opened, as the
/// server's offline export of it (core ADR 0927, with its folder chain), and the notification list when it was read.
/// Best effort: a failure to keep something never fails what the user was doing.
/// </summary>
public sealed class CacheKeeper(OfflineCache cache, ApiCore core, Func<OfflineChoices> choices)
{
    private readonly DocumentsClient _documents = new(core, () => new RemindersClient(core));
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Keeps a document the user just opened, if documents opened on the phone are kept.</summary>
    public async Task KeepDocumentAsync(Guid id, string name, LinkMap links, CancellationToken cancellationToken = default)
    {
        if (choices() is not { Enabled: true, OpenedDocuments: true } || !cache.Exists)
        {
            return;
        }

        await GuardedAsync(async () => await ExportAsync(id, links, folderRoot: null, cancellationToken) is { } item ? item with { Opened = true } : null,
            cancellationToken);
    }

    /// <summary>
    /// The server's offline export of a document or folder, as a kept item; null where the installation does not offer
    /// it (older than core ADR 0927), which keeps nothing rather than something rebuilt on the phone.
    /// </summary>
    public async Task<KeptItem?> ExportAsync(Guid id, LinkMap links, Guid? folderRoot, CancellationToken cancellationToken)
    {
        // A listing row may not carry the rel; the document resource does. One read, then every rel from it.
        if (links.Href("offlineExport") is null && links.Href("self") is { } self)
        {
            links = await _documents.GetDocumentLinksAsync(self, cancellationToken);
        }

        return links.Href("offlineExport") is { } href
            ? new KeptItem(Export: await core.Http.GetByteArrayAsync(href, cancellationToken), Anchor: id, FolderRoot: folderRoot)
            : null;
    }

    /// <summary>Keeps the notification list as the server answered it, if notifications are kept.</summary>
    public async Task KeepNotificationsAsync(IReadOnlyList<NotificationsClient.NotificationInfo> notifications, CancellationToken cancellationToken = default)
    {
        if (choices() is not { Enabled: true, Notifications: true } || !cache.Exists)
        {
            return;
        }

        await GuardedAsync(() => Task.FromResult<KeptItem?>(new KeptItem(
            Notifications: [.. notifications.Select(n => new CachedNotification(
                n.Id, n.Type, n.Title, n.Body, n.DocumentId, n.CreatedAt, n.IsRead,
                n.SystemTitleToken, n.SystemBodyToken, n.SystemArguments))])),
            cancellationToken);
    }

    // Never asks for the card: a locked cache takes the item into its journal (see OfflineCache.KeepAsync).
    private async Task GuardedAsync(Func<Task<KeptItem?>> read, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (await read() is { } item)
            {
                await cache.KeepAsync(item, cancellationToken);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or IOException)
        {
            ApiClientSettings.Logger.LogWarning(e, "Could not keep something in the offline cache; it is read online as before");
        }
        finally
        {
            _gate.Release();
        }
    }
}
