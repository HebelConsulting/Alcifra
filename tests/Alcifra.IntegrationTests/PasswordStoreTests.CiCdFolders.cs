using Alcifra.Api.PasswordStores;
using Alcifra.Domain.Masks;
using Microsoft.EntityFrameworkCore;

namespace Alcifra.IntegrationTests;

// The CI/CD store's FOLDERS (#2663, ADR 1084 amendment): the Password Store's containment and store resolution,
// through the same family model (ADR 0877) — a secret filed in a folder must still resolve to its STORE, because the
// store is what its entries are sealed to.
public sealed partial class PasswordStoreTests
{
    [Fact]
    public async Task A_CI_CD_store_holds_folders_and_secrets_and_nothing_else_and_they_live_nowhere_else()
    {
        await SeedAsync();
        var repository = await AddAsync($"Team {Guid.NewGuid():N}", null, WellKnownMaskIds.Repository);
        var store = await AddAsync("Team pipelines", repository, WellKnownMaskIds.CiCdStore);
        var folder = await AddAsync("Deploy", store, WellKnownMaskIds.CiCdFolder);
        await AddAsync("Nested", folder, WellKnownMaskIds.CiCdFolder);
        await AddAsync("Prod token", folder, WellKnownMaskIds.CiCdSecret);
        await AddAsync("Root secret", store, WellKnownMaskIds.CiCdSecret);

        await Assert.ThrowsAsync<TypedFolderContainmentException>(() => AddAsync("A plain folder", store, WellKnownMaskIds.Folder));
        await Assert.ThrowsAsync<TypedFolderContainmentException>(() => AddAsync("A password folder", store, WellKnownMaskIds.PasswordFolder));
        await Assert.ThrowsAsync<TypedFolderContainmentException>(() => AddAsync("Loose secret", repository, WellKnownMaskIds.CiCdSecret));
        await Assert.ThrowsAsync<TypedFolderContainmentException>(() => AddAsync("Loose folder", repository, WellKnownMaskIds.CiCdFolder));
    }

    [Fact]
    public async Task A_secret_filed_in_a_CI_CD_folder_still_resolves_to_its_store()
    {
        await SeedAsync();
        Guid secretId;
        Guid folderId;
        Guid store;
        using (var db = Ctx())
        {
            var repository = await AddAsync($"Team {Guid.NewGuid():N}", null, WellKnownMaskIds.Repository);
            store = await AddAsync("Team pipelines", repository, WellKnownMaskIds.CiCdStore);
            folderId = await AddAsync("Deploy", store, WellKnownMaskIds.CiCdFolder);
            secretId = await AddAsync("Prod token", folderId, WellKnownMaskIds.CiCdSecret);
        }

        using (var db = Ctx())
        {
            var tree = new PasswordStoreTree(db);
            var secret = await tree.FindAsync(secretId, CancellationToken.None);
            Assert.NotNull(secret);
            Assert.Equal(PasswordItemKind.Entry, secret.Kind);
            Assert.Equal(store, secret.StoreId);
            Assert.Equal(SealedStoreFamily.CiCd, secret.Family);

            var folder = await tree.FindAsync(folderId, CancellationToken.None);
            Assert.NotNull(folder);
            Assert.Equal(PasswordItemKind.Folder, folder.Kind);
            Assert.Equal(store, folder.StoreId);
        }
    }
}
