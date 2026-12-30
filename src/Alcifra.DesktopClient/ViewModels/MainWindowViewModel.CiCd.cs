using Alcifra.ApiClient.CiCd;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>
/// The CI/CD store in the workbench (ADR 1084, owner 2026-11-09): a CI/CD secret met in the Repositories tree shows its
/// targets, key names and variables in the preview at once, its values after one open with the key; the store's New ▸
/// offers a secret through the store's own door, and Edit changes one in a single sealed version.
/// </summary>
public partial class MainWindowViewModel
{
    /// <summary>The seeded mask's name, which a listing row carries (<c>WellKnownMaskSeeder</c>).</summary>
    private const string CiCdSecretMask = CiCdMasks.SecretMaskName;

    /// <summary>Set by the window: asks where to save a file under the suggested name, writes it, false when cancelled.</summary>
    public Func<string, byte[], Task<bool>>? SaveCiCdFile { get; set; }

    /// <summary>Set by the window: shows the editor; true when it saved.</summary>
    public Func<CiCdEntryEditorViewModel, Task<bool>>? ShowCiCdEditor { get; set; }

    private CiCdStoreClient CiCd => new(_api!.Core, PasswordKeyOpener.ForSession(_api.IsArchive));

    private bool DetailIsCiCdSecret() =>
        SelectedItem is { IsFolder: false } selected && selected.Id == _selectedDocumentId
        && string.Equals(selected.DocumentType, CiCdSecretMask, StringComparison.Ordinal);

    /// <summary>
    /// The selected secret's preview, addressed from the CLICKED ROW (ADR 0559): the row names the DOCUMENT, and the
    /// entry's own resource — whose rels its values are opened and saved through — is resolved through the store's
    /// descendants listing, so a secret filed in a CI/CD folder (#2663) resolves like one at the root.
    /// </summary>
    private async Task ShowCiCdSecretAsync()
    {
        var documentId = _selectedDocumentId;
        Preview.Reset(Strings.Get("PwOpening"));
        try
        {
            var client = CiCd;
            if (SelectedItem is not { } clicked || clicked.Id != documentId)
            {
                throw new InvalidOperationException(Strings.Get("CiCdNotYours"));
            }

            // #2673 handed the clicked row's DOCUMENT href straight to the entry parser, which reads a store-entry
            // shape (storeId/eTag/canEdit) off it and threw KeyNotFoundException (#2702). The entry resource is
            // reached through the store's descendants listing — the resolution the phone shares (ADR 0877/0543).
            if (await CiCdDocuments.EntryOfAsync(client, clicked.Id) is not { } found)
            {
                throw new InvalidOperationException(Strings.Get("CiCdNotYours"));
            }

            var entry = found.Entry;
            if (_selectedDocumentId == documentId)
            {
                var preview = new CiCdEntryPreviewViewModel(entry, client, SecretServices, found.Store)
                {
                    SaveFile = (name, bytes) => SaveCiCdFile?.Invoke(name, bytes) ?? Task.FromResult(false),
                };
                preview.Edit = EditCiCdSecretAsync;
                preview.Reseal = ResealCiCdStoreAsync;
                Preview.ShowCiCdEntry(preview);
            }
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException or Alcifra.ApiClient.ApiActionException
            && _selectedDocumentId == documentId)
        {
            Preview.Reset(e.Message);
        }
    }

    // Owner, 2026-12-30: once the key has opened a secret, a store whose envelopes no longer match its readers'
    // certificates is re-sealed automatically (one PIN for every secret — the shared reseal path of ADR 0964/1084).
    private async Task ResealCiCdStoreAsync(CiCdEntryPreviewViewModel preview)
    {
        if (_api is null || preview.Store is not { CanReseal: true } store)
        {
            return;
        }

        PasswordKeyOpener.UserAsked();
        try
        {
            var outcome = await CiCd.Store.ResealAsync(store);
            var fresh = await CiCd.GetStoreAsync(store.Links.Href("self")
                ?? throw new InvalidOperationException($"'{store.Name}' advertised no 'self' rel (ADR 0543)."));
            preview.ApplyReseal(fresh, outcome);
            Status = PasswordNotices.Describe(outcome);
        }
        catch (Exception e) when (PasswordsTabViewModel.IsReported(e))
        {
            preview.ApplyResealFailure(PasswordWork.Describe(e) ?? string.Empty);
        }
    }

    /// <summary>A new secret in the CI/CD store or folder the tree node is, from the editor: nothing is sent before Save.</summary>
    /// <remarks>
    /// The target is the folder the menu was opened on (#2663) — a store at the root, or a folder inside it; the folder
    /// resource carries the same create rel and the same availability the store does. It is resolved from the node's
    /// DOCUMENT id through the store's own listing, as the preview resolves a secret — a subfolder's document href is
    /// not a store-folder resource, and handing it to the folder parser threw KeyNotFoundException on save (the
    /// owner's crash, 2026-12-12; the very lesson of #2702, one door over).
    /// </remarks>
    public async Task CreateCiCdSecretAsync(TreeNodeViewModel node)
    {
        if (_api is null || ShowCiCdEditor is not { } show)
        {
            return;
        }

        var client = CiCd;
        if (await CiCdDocuments.FolderOfAsync(client, node.Id) is not { } folder)
        {
            Status = Strings.Get("CiCdNotYours");
            return;
        }

        var editor = new CiCdEntryEditorViewModel(null, async (name, content) =>
        {
            // The client's own door refuses where the person may not create (ADR 0982), with the shared sentence.
            await client.CreateAsync(folder, name, content);
        });
        if (await show(editor))
        {
            Status = string.Format(Strings.Get("CiCdCreated"), editor.Name.Trim());
            await ShowNewChildInTreeAsync(node.Id);
            if (_currentFolderId == node.Id)
            {
                await LoadFolderContentsAsync(node.Id);
            }
        }
    }

    // Edit: the values are opened first (the preview may already hold them), so the version carries the tag of that read.
    private async Task EditCiCdSecretAsync(CiCdEntryPreviewViewModel preview)
    {
        if (ShowCiCdEditor is not { } show)
        {
            return;
        }

        if (preview.Opened is null)
        {
            await preview.OpenCommand.ExecuteAsync(null);
        }

        if (preview.Opened is not { } opened)
        {
            return;
        }

        var client = CiCd;
        var editor = new CiCdEntryEditorViewModel(opened, (_, content) => client.SaveAsync(opened, content));
        if (await show(editor))
        {
            Status = string.Format(Strings.Get("CiCdSaved"), opened.Entry.Name);
            await ShowCiCdSecretAsync();
        }
    }
}
