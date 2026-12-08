using Alcifra.Api.PasswordStores;
using Alcifra.Domain.Masks;

namespace Alcifra.UnitTests;

// The CI/CD store gained FOLDERS (#2663, ADR 1084 amendment): a `CiCdFolder` mask mirroring the Password Store's
// `PasswordFolder`, with the family model parameterised rather than a second implementation (ADR 0877). These pins
// hold the three seams that make it work — the family, the catalogue's containment, and the shared tree's kind
// mapping — because a folder that is declared but not ADMITTED, or admitted but not UNDERSTOOD, is a store that
// silently stays flat.
public class CiCdFolderMaskTests
{
    [Fact]
    public void The_family_declares_its_folder_mask()
    {
        Assert.Equal(WellKnownMaskIds.CiCdFolder, SealedStoreFamily.CiCd.FolderMask);
        Assert.Equal(WellKnownMaskIds.PasswordFolder, SealedStoreFamily.Password.FolderMask);
        Assert.Same(SealedStoreFamily.CiCd, SealedStoreFamily.Of(WellKnownMaskIds.CiCdFolder));
    }

    [Fact]
    public void The_store_and_its_folders_admit_folders_and_secrets()
    {
        // Two-directional, exactly like the password store's rows: a secret outside a store has nobody to be sealed
        // to, and a plain document inside one would be a secret nobody sealed.
        foreach (var folder in new[] { WellKnownMaskIds.CiCdStore, WellKnownMaskIds.CiCdFolder })
        {
            var rule = WellKnownMaskIds.TypedFolderRules.Single(r => r.FolderMaskId == folder);
            Assert.Contains((WellKnownMaskIds.CiCdFolder, "CI/CD Folder"), rule.Admits);
            Assert.Contains((WellKnownMaskIds.CiCdSecret, "CI/CD Secret"), rule.Admits);
        }
    }

    [Fact]
    public void The_shared_tree_understands_both_as_store_kinds()
    {
        Assert.Equal(PasswordItemKind.Store, PasswordStoreTree.KindOf(WellKnownMaskIds.CiCdStore));
        Assert.Equal(PasswordItemKind.Folder, PasswordStoreTree.KindOf(WellKnownMaskIds.CiCdFolder));
        Assert.Equal(PasswordItemKind.Entry, PasswordStoreTree.KindOf(WellKnownMaskIds.CiCdSecret));
    }

    [Fact]
    public void A_CI_CD_folder_is_a_folder_mask_and_a_sealed_store_mask()
    {
        Assert.Contains(WellKnownMaskIds.CiCdFolder, WellKnownMaskIds.FolderMasks);
        Assert.DoesNotContain(WellKnownMaskIds.CiCdFolder, WellKnownMaskIds.ItemMasks);
        // WORM, retention and legal hold exempt, like every sealed-store mask: a superseded secret lives its undo
        // window only, and a folder belongs to the store's lifecycle.
        Assert.Contains(WellKnownMaskIds.CiCdFolder, WellKnownMaskIds.SealedStoreMasks);
        // NOT sealed CONTENT: a folder holds no bytes of its own.
        Assert.DoesNotContain(WellKnownMaskIds.CiCdFolder, WellKnownMaskIds.SealedContentMasks.Keys);
    }
}
