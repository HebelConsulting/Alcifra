using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.ApiClient.PasswordStore;

namespace Alcifra.ApiClient.Offline;

/// <summary>A password store that needs an urgent re-seal, and the ids of every entry in it (#159).</summary>
public sealed record UrgentStore(Guid Id, string Name, IReadOnlyList<Guid> Entries);

/// <summary>
/// Which password stores need an urgent re-seal (#159, core ADR 0964): a key that could read them was revoked, so their
/// entries are still sealed to it, the phone's offline copies too. Read at each refresh of the offline copy.
/// </summary>
public static class UrgentStores
{
    /// <summary>
    /// Every store that is urgent now, with its entries; empty where the installation has no password store; null when
    /// the stores could not be read, so a refresh changes nothing it cannot confirm.
    /// </summary>
    public static async Task<IReadOnlyList<UrgentStore>?> ReadAsync(ApiCore core, CancellationToken cancellationToken = default)
    {
        try
        {
            if (!await PasswordStoreList.OfferedAsync(core, cancellationToken))
            {
                return [];
            }

            var client = new PasswordStoreClient(core);
            var (stores, _) = await client.ListStoresAsync(cancellationToken);
            var urgent = new List<UrgentStore>();
            foreach (var store in stores)
            {
                var root = await client.GetFolderAsync(store.Href, cancellationToken);
                if (root.UrgentReseal)
                {
                    var entries = new List<Guid>();
                    await AddEntriesAsync(client, root, entries, cancellationToken);
                    urgent.Add(new UrgentStore(store.Id, store.Label, entries));
                }
            }

            return urgent;
        }
        catch (Exception e) when (e is HttpRequestException or ApiActionException or InvalidOperationException or TaskCanceledException
            && !cancellationToken.IsCancellationRequested)
        {
            ApiClientSettings.Logger.LogWarning(e, "The offline copy could not read which password stores need an urgent re-seal; nothing is dropped this time");
            return null;
        }
    }

    private static async Task AddEntriesAsync(PasswordStoreClient client, PasswordFolderInfo folder, List<Guid> entries, CancellationToken cancellationToken)
    {
        foreach (var item in folder.Items)
        {
            if (item.IsFolder)
            {
                await AddEntriesAsync(client, await client.GetFolderAsync(item.Href, cancellationToken), entries, cancellationToken);
            }
            else
            {
                entries.Add(item.Id);
            }
        }
    }
}
