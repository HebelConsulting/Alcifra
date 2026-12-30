using Avalonia.Controls;
using Avalonia;
using Avalonia.Input;
using Avalonia.VisualTree;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

// The repository tree's handlers (#519 continues #466's split of this code-behind by feature): the tap that
// re-shows a folder's contents, the context menu itself, and everything that menu offers -- rename, delete,
// upload, move, sort order, legal hold, place reference, references, manage access, take over, refresh and
// follow.
//
// Same class, so the context-node field and the dialog helpers stay reachable without being passed anywhere.
public partial class MainWindow
{
    // Tap a tree folder → re-show its contents even if it's already the selected node (re-syncs the list
    // after the contents pane drilled elsewhere). ReselectTreeFolderAsync no-ops for a different node or when
    // the list already shows this one, so a genuinely new selection stays with OnSelectedTreeNodeChanged.
    private void OnTreeItemTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        if ((e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<TreeViewItem>().FirstOrDefault() is not { DataContext: TreeNodeViewModel node } item)
        {
            return;
        }

        // A single click opens (expands) the folder to reveal its sub-folders — unless the click was on the
        // expand/collapse chevron, which toggles it itself so collapsing still works.
        var onChevron = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Avalonia.Controls.Primitives.ToggleButton>().Any() ?? false;
        if (!onChevron && !node.IsLauncher)
        {
            node.IsExpanded = true;
        }

        Safe.Fire(() => vm.ReselectTreeFolderAsync(node));
    }

    // Right-clicking a tree folder targets it for the context-menu actions (and selects it so the New-subfolder
    // action files into it). Suppress the menu over empty space / launcher nodes.
    private TreeNodeViewModel? _treeContextNode;

    internal void OnTreeContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        _treeContextNode = (e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<TreeViewItem>().FirstOrDefault()?.DataContext as TreeNodeViewModel;
        if (_treeContextNode is null or { IsLauncher: true } && DataContext is MainWindowViewModel)
        {
            e.Handled = true; // no folder / a launcher node under the cursor — don't show the folder menu
            return;
        }

        if (DataContext is MainWindowViewModel vm && _treeContextNode is { } node)
        {
            vm.SelectedTreeNode = node;
            vm.TreeContextHasReferences = node.HasReferences;
            // Read from the RIGHT-CLICKED node, not from pane state (ADR 0559): the pane describes whatever
            // last finished loading, which during a load is a different folder than the one under the cursor.
            vm.TreeContextCanCreateChild = node.CanCreateChildren;
            vm.TreeContextCanTakeOver = node.HasRel("take-over");
            // The destructive half, from the same right-clicked node and for the same reason (#858).
            vm.TreeContextCanEditIndexData = node.CanEditIndexData;
            vm.TreeContextCanMove = node.CanMove;
            vm.TreeContextCanDelete = node.CanDelete;
            vm.TreeContextCanManageAccess = node.CanManagePermissions;

            // Built from what the node ADMITS rather than from rels the client knows by name (#673): the server
            // sends the label and the address, so this loop needs no case per family and a mask nobody
            // hardcoded still gets an entry.
            vm.TreeContextAdmits = [.. node.Admits.Select(a =>
                TreeMenuEntry.Create(a.Name,
                    // The glyph the thing will WEAR once it exists — and the FALLBACK is the plain kind
                    // glyph, not an add-glyph. These entries sit under "New", so the verb is already said:
                    // a plus on one of them made Folder read as a different sort of action from its
                    // siblings, which wear their mask's own icon. Seen in the built menu, not in a diff.
                    Services.MaskIcon.For(a.Icon) ?? (a.Folder ? "mdi-folder" : "mdi-file-document-outline"),
                    () => Safe.Fire(() => CreateAdmittedAsync(vm, node, a))))];

            // A CI/CD store's secret (ADR 1084) is not among what a folder admits: it is made only through the store's own
            // door, with its values sealed on this machine first, so a client that would ask only for a name must never be
            // offered it. This client has the editor, so it adds the entry itself for a node wearing the store's token;
            // the store's own rel then says whether this person may make one.
            // By MASK NAME, deliberately not the icon token (Alcifra.ApiClient.CiCd.CiCdMasks' own rule): the token
            // heals into the mask rows only once the server runs a release that seeds it, so on a lagging instance
            // (the vendor's, 2026-12-12) a CI/CD folder carried none and this entry never appeared.
            if (Alcifra.ApiClient.CiCd.CiCdMasks.IsStore(node.DocumentType) || Alcifra.ApiClient.CiCd.CiCdMasks.IsFolder(node.DocumentType))
            {
                vm.TreeContextAdmits.Add(TreeMenuEntry.Create(Strings.Get("CiCdNewSecret"), Services.MaskIcon.For("cicd-secret") ?? "mdi-shield-key",
                    () => Safe.Fire(() => vm.CreateCiCdSecretAsync(node))));
            }

            // A password ENTRY (ADR 0964) has the same shape for the same reason (ADR 0982): its content is sealed on this
            // machine before anything is sent, so the folder's generic name prompt can never make one — which is why the
            // server admits only Password folders here. The one sealing editor is the Passwords tab's, so the entry takes
            // the user there: its store/folder selected, the form open, or — where the server withholds entries — the
            // disabled button and its reason (owner's walk, 2026-12-03). Never in an archive: that workbench is read-only.
            if (!vm.IsArchive && node.MaskIconToken is "password-store" or "password-folder")
            {
                vm.TreeContextAdmits.Add(TreeMenuEntry.Create(Strings.Get("PwNewEntry"), Services.MaskIcon.For("password-entry") ?? "mdi-key",
                    () => Safe.Fire(() => vm.CreatePasswordEntryFromTreeAsync(node))));
            }

            vm.TreeContextCanCreateAny = vm.TreeContextAdmits.Count > 0;
        }
    }

    // One create for every kind the folder offered. The address, the label and — since the client cannot know
    // the mask — WHICH QUESTION TO ASK all come from the entry the server sent, so this needs no case per
    // family and a mask nobody hardcoded still works.
    private async Task CreateAdmittedAsync(MainWindowViewModel vm, TreeNodeViewModel node, Alcifra.ApiClient.CreatableChild admitted)
    {
        if (admitted.Prompt == "note")
        {
            if (await new NewNoteDialog().ShowDialog<NewNoteDialog.Result?>(this) is { } note)
            {
                await vm.CreateNoteAsync(node.Id, admitted.Href, note.Title, note.Body);
            }

            return;
        }

        // A person and an event get the Contacts/Calendar tabs' OWN dialogs (#689), reused rather than
        // reimplemented: two forms for one object is how they come to disagree about which fields are
        // required. The folder is handed in as the single target, which both fixes the destination and hides
        // the dialog's collection picker (it draws only above one). Nothing is created until Save.
        if (admitted.Prompt is "contact" or "appointment")
        {
            await TreeCreateDialogs.CreateAsync(this, vm, node, admitted);
            return;
        }

        // A kind with REQUIRED fields gets its whole form (#2217, ADR 1067, the decisions of Mobile #271): a name alone
        // would be refused for values it had no way to send, and the user would learn which fields a kind needs from the
        // refusal. The form is read from the definition the entry advertised; a kind without required fields keeps the
        // name prompt below.
        if (await vm.NewItemFormAsync(admitted) is { } form)
        {
            var formDialog = new NewItemDialog(form);
            if (admitted.NameValuesHref is { Length: > 0 } names)
            {
                formDialog.CompleteFrom((typed, cancellationToken) =>
                    vm.NameSuggestionsAsync(names, admitted.NameValuesAreMultiple, typed, cancellationToken));
            }

            if (await formDialog.ShowDialog<NewItemViewModel?>(this) is { } filled)
            {
                await vm.CreateSubfolderAsync(node.Id, admitted.Href, filled.Name.Trim(), admitted.MaskId, filled.FieldValues());
            }

            return;
        }

        // Titled with the mask's own name, so the user is told which of the kinds on the menu they picked —
        // and so a tenant-authored folder mask reads correctly without a string of its own.
        var dialog = new NewFolderDialog(admitted.Name, admitted.Name);

        // The name completes as you type when the server said where from (ABI 0.21). The href came from the
        // ENTRY, and only a QUERY is appended to it — following an advertised address, not composing one
        // (ADR 0557).
        if (admitted.NameValuesHref is { Length: > 0 } vocabulary)
        {
            dialog.CompleteFrom((typed, cancellationToken) =>
                vm.NameSuggestionsAsync(vocabulary, admitted.NameValuesAreMultiple, typed, cancellationToken));
        }

        var name = await dialog.ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(name))
        {
            // The href the ENTRY carried, never one composed from the node: following the address that granted
            // the affordance is what stops the gate and the action drifting apart (ADR 0543/0559).
            await vm.CreateSubfolderAsync(node.Id, admitted.Href, name, admitted.MaskId);
        }
    }


    internal void OnTreeRename(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node)
        {
            return;
        }

        var name = await new RenameDialog(node.Name).ShowDialog<string?>(this);
        if (!string.IsNullOrWhiteSpace(name) && name != node.Name)
        {
            await vm.RenameFolderAsync(node.Href("self"), name);
        }
    });

    internal void OnTreeDelete(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && _treeContextNode is { } node
            && await new ConfirmDialog(
                string.Format(Strings.Get(Alcifra.Presentation.DeleteConfirmation.QuestionKey(isReference: false, isFolder: true)), node.Name),
                Strings.Get(Alcifra.Presentation.DeleteConfirmation.ButtonKey(isReference: false))).ShowDialog<bool>(this))
        {
            await vm.DeleteFolderAsync(node.Id, node.Href("self"));
        }
    });

    // ---- The rest of the tree context menu's folder actions (ADR "Tree-pane context menu") ----------------
    // Each targets the RIGHT-CLICKED node (_treeContextNode), not the contents-list SelectedItem — a tree
    // right-click means "this folder". The selection-scoped ones (Export, folder sort) work off the fact that
    // OnTreeContextRequested has already made the node the current selection.

    // Upload files into the right-clicked folder. Reuses the drag-and-drop path (UploadDroppedFilesAsync), so
    // duplicate detection and per-file error reporting behave identically to a drop.
    internal void OnTreeUpload(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node)
        {
            return;
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Alcifra.Localization.Strings.Get("Upload"),
            AllowMultiple = true,
        });
        if (files.Count > 0)
        {
            await vm.UploadDroppedFilesAsync(files, node.Links);
        }
    });

    internal void OnTreeMove(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node
            || vm.CreateMoveTargetPickerViewModel() is not { } picker)
        {
            return;
        }

        if (await new FolderPickerDialog { DataContext = picker }.ShowDialog<FilingResult?>(this) is { } result)
        {
            await vm.MoveFolderAsync(node.Href("self"), node.Name, result.TargetId);
        }
    });

    // This subtree as a signed .alcifra (ADR 0961, owner 2026-12-03): the file the offline workbench opens — and the
    // one the OS hands back through the file association on a double-click. The endpoint's own gate answers first:
    // a tenant that forbids offline copies refuses here with its reason.
    internal void OnTreeSaveArchive(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node || node.Links is not { } row)
        {
            return;
        }

        // Refusals come before the picker (owner, 2026-12-30): a tenant with no recovery certificate, no signing key
        // or a caller without a certificate says so now, not after every folder was ticked.
        try
        {
            await vm.EnsureArchiveAvailableAsync(node.DocumentSelfHref);
        }
        catch (Exception ex) when (ex is Alcifra.ApiClient.ApiActionException or HttpRequestException or InvalidOperationException)
        {
            await ConfirmDialog.Notice(Alcifra.Localization.Strings.Get("CtxSaveArchive").TrimEnd('…'), ex.Message,
                Alcifra.Localization.Strings.Get("Ok")).ShowDialog(this);
            return;
        }

        if (vm.CreateSaveArchivePicker(node.Id, node.Name, row) is not { } picker)
        {
            return;
        }

        // #2633 (owner decision 2026-12-06): the dialog carries a checkbox tree of the filing roots, the raised node
        // ticked — several repositories and/or folders go into ONE archive.
        if (await new SaveArchiveDialog { DataContext = picker }.ShowDialog<SaveArchiveSelection?>(this) is not { } selection)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Alcifra.Localization.Strings.Get("CtxSaveArchive").TrimEnd('…'),
            SuggestedFileName = selection.PrimaryName,
            DefaultExtension = "alcifra",
            FileTypeChoices = [new FilePickerFileType($"{Alcifra.Localization.Strings.ProductName} archive") { Patterns = ["*.alcifra"] }],
        });
        if (file?.TryGetLocalPath() is not { } path)
        {
            return;
        }

        try
        {
            await vm.SaveArchiveAsync(selection, path);
        }
        catch (Exception ex) when (ex is Alcifra.ApiClient.ApiActionException or HttpRequestException or InvalidOperationException)
        {
            await ConfirmDialog.Notice(Alcifra.Localization.Strings.Get("CtxSaveArchive").TrimEnd('…'), ex.Message,
                Alcifra.Localization.Strings.Get("Ok")).ShowDialog(this);
        }
    });

    // Opens an .alcifra from the signed-in workbench, with no OS association involved (owner's report, 2026-12-07:
    // while signed in the app offered no such entry, and the file association was silenced by the activation bug).
    // A LOCAL act: no server to ask, so — unlike Save archive… — it is never gated by a rel.
    internal void OnTreeOpenArchive(object? sender, RoutedEventArgs e) => OpenArchiveFromDisk();

    /// <summary>Opens an .alcifra picked from disk — shared by the tree's entry, the title bar's button and the
    /// ⌘⇧O / Ctrl+Shift+O chord. A LOCAL act: no server to ask, so — unlike Save archive… — it is never gated by a
    /// rel.</summary>
    internal void OpenArchiveFromDisk() => Safe.Fire(async () =>
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Alcifra.Localization.Strings.Get("LogonOpenArchive").TrimEnd('…'),
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType($"{Alcifra.Localization.Strings.ProductName} archive") { Patterns = ["*.alcifra"] }],
        });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path)
        {
            await Services.ArchiveLaunch.OpenAndShowAsync(path, this);
        }
    });

    // Puts the detail pane's folder-settings row into edit mode for the right-clicked folder (its contents sort
    // order) — the same editor its "Edit" button opens.
    internal void OnTreeFolderSort(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.BeginFolderSortEditCommand.Execute(null);
        }
    }

    internal void OnTreePlaceLegalHold(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node)
        {
            return;
        }

        if (await new LegalHoldDialog(node.Name).ShowDialog<LegalHoldDialog.Result?>(this) is { } result)
        {
            await vm.CreateLegalHoldAsync(result.Name, result.Reason, node.Id);
        }
    });

    // Place a reference (shortcut) to the right-clicked folder in another folder — the picker chooses where.
    internal void OnTreePlaceReference(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node
            || vm.CreateMoveTargetPickerViewModel(FolderPickerPurpose.PlaceReference) is not { } picker)
        {
            return;
        }

        if (await new FolderPickerDialog { DataContext = picker }.ShowDialog<FilingResult?>(this) is { } result)
        {
            await vm.PlaceReferenceAsync(node.Id, node.Name,
                result.TargetLinks?.Href("references")
                ?? throw new InvalidOperationException("The picked folder advertised no 'references' rel (ADR 0543/0555)."));
        }
    });

    internal void OnTreeReferences(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node
            || vm.CreateReferencesViewModel(node.Id, node.Name, node.DocumentSelfHref) is not { } references)
        {
            return;
        }

        await references.LoadAsync();
        var result = await new ReferencesDialog { DataContext = references }.ShowDialog<ReferencesDialogResult?>(this);
        if (result is { } r)
        {
            if (r.Promote)
            {
                await vm.PromotePrimaryLocationAsync(references.DocumentSelfHref, references.ItemId, r.FolderId,
                    r.FolderHref ?? throw new InvalidOperationException("The referencing-folder row advertised no 'open' rel (ADR 0543/0555)."));
            }
            else
            {
                await vm.OpenFolderAsync(
                    r.FolderHref ?? throw new InvalidOperationException("The referencing-folder row advertised no 'open' rel (ADR 0543/0555)."),
                    references.ItemId);
            }
        }
    });

    // Manage access on the right-clicked TREE folder (ADR "Tree-pane context menu with manage-access"). The
    // contents-list menu's OnManageAccess acts on SelectedItem; a tree node isn't a list row, so this targets
    // _treeContextNode instead. The dialog self-gates on the caller's own CanManagePermissions.
    internal void OnTreeManageAccess(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.Api is not { } api || _treeContextNode is not { } node)
        {
            return;
        }

        var mvm = new ManageAccessViewModel();
        await mvm.SetupAsync(api, node.DocumentSelfHref, node.Name);
        await new ManageAccessDialog(mvm).ShowDialog(this);
    });

    // Take over a user's personal space (ADR 0672). The href comes from the RIGHT-CLICKED node, never from
    // pane state and never composed — the listing advertised it, and only to a caller who may perform it.
    internal void OnTreeTakeOver(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || _treeContextNode is not { } node || !node.HasRel("take-over"))
        {
            return;
        }

        var message = string.Format(Strings.Get("TakeOverConfirm"), node.Name);
        if (await new ConfirmDialog(message, Strings.Get("CtxTakeOver")).ShowDialog<bool>(this))
        {
            await vm.TakeOverPersonalSpaceAsync(node.Name, node.Href("take-over"));
        }
    });

    internal void OnTreeRefresh(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm)
        {
            await vm.RefreshCommand.ExecuteAsync(null);
        }
    });

    internal void OnTreeToggleFollow(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && _treeContextNode is { } node)
        {
            await vm.ToggleFolderSubscriptionAsync(node.DocumentSelfHref);
        }
    });
}
