using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.Views;

// The document/session handlers of the workbench window (issue #466 split the code-behind by feature family):
// legal holds, versions + comparisons, manage access, save-as, references, the intray row actions, check-out,
// recycle bin, and the WebDAV mount buttons. Same class — view-glue whose logic lives in the view models.
public partial class MainWindow
{
    // Place a legal hold on the selected contents-list item — creates a new matter covering it.
    internal void OnPlaceLegalHold(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedItem is not { } node || node.IsReference)
        {
            return;
        }

        if (await new LegalHoldDialog(node.Name).ShowDialog<LegalHoldDialog.Result?>(this) is { } result)
        {
            await vm.CreateLegalHoldAsync(result.Name, result.Reason, node.Id);
        }
    });

    internal void OnNewLegalHold(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && await new LegalHoldDialog().ShowDialog<LegalHoldDialog.Result?>(this) is { } result)
        {
            await vm.CreateLegalHoldAsync(result.Name, result.Reason, null);
        }
    });

    internal void OnReleaseLegalHold(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedLegalHold is not { } hold)
        {
            return;
        }

        var message = $"Release '{hold.Name}'? Its documents are unfrozen unless another active hold still covers them.";
        if (await new ConfirmDialog(message, "Release").ShowDialog<bool>(this))
        {
            await vm.ReleaseSelectedHoldAsync();
        }
    });

    // Double-click on a held document = Go to (the search-results gesture); single click already selected it.
    private void OnGoToHoldItem(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.GoToSelectedHoldItemCommand.Execute(null);
        }
    }

    // Save as…: pick a destination via the native save-file dialog, then download the document's bytes there.
    // Triggered from both the ribbon button and the row context menu.
    // Compare two versions of the selected document (ADR "Document version comparison") — an inline diff dialog
    // (plus an optional Beyond Compare launch when installed).
    // Versions dialog (ADR "Versions dialog") — list versions with Open/Save-as/Make-current + a Compare launcher.
    internal void OnVersions(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.Api is not { } api || vm.SelectedItem is not { IsFolder: false } node)
        {
            return;
        }

        var vvm = new VersionsViewModel();
        await vvm.SetupAsync(api, node.Id, node.Name, node.Href("versions"));
        var dialog = new VersionsDialog(vvm);
        vvm.RequestClose = dialog.Close;
        await dialog.ShowDialog(this);
        if (vvm.Changed)
        {
            await vm.ReloadSelectedDetailAsync();
        }
    });

    internal void OnCompareVersions(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.Api is not { } api || vm.SelectedItem is not { IsFolder: false } node)
        {
            return;
        }

        var cvm = new CompareVersionsViewModel();
        await cvm.SetupAsync(api, node.Id, node.Name, node.Href("versions"));
        var dialog = new CompareVersionsDialog(cvm);
        await dialog.ShowDialog(this); // compare is read-only now — "Make current" lives on the Versions dialog (#265)
    });

    // Compare a checked-out document's working copy against its current version (ADR 0517) — inline unified diff +
    // an optional Beyond Compare launch. Shown only on modified rows (the row's Tag carries the CheckoutRowViewModel).
    // The Check-out twin of IntrayItemFrom (#521): a context menu hands over its own row as the Tag, a ribbon
    // button hands over nothing and means the SELECTION. One expression, so the two surfaces cannot drift into
    // disagreeing about which document they act on — and neither consults the detail pane (ADR 0559).
    private static CheckoutRowViewModel? CheckoutRowFrom(object? sender, MainWindowViewModel vm) =>
        (sender as Control)?.Tag as CheckoutRowViewModel ?? vm.Checkout.SelectedRow;

    // Rotate/Sort the WORKING COPY (ADR 0593): the intray recipe against the check-out's pages resource — the
    // rels are re-read at click time so the dialog opens on what the resource says NOW, and one request writes
    // the whole arrangement into the stash. The archive changes only through a normal check-in.
    internal void OnCheckoutSortPages(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.Api is not { } api
            || CheckoutRowFrom(sender, vm) is not { } row || row.Item is not { } item
            || item.Href("pages") is not { } pagesHref
            || await api.Intray.GetAsync(pagesHref) is not { SortHref: { } sortHref } pages)
        {
            return;
        }

        var thumbnails = await IntrayPageThumbnails.LoadForCheckoutAsync(item, pages.PageCount);
        var dialog = new SortPagesDialog(row.DisplayName, thumbnails);
        if (await dialog.ShowDialog<SortPagesDialog.Result?>(this) is not { } arrangement)
        {
            return;
        }

        try
        {
            await api.Intray.SortAsync(sortHref, arrangement.Order, arrangement.Rotations.Count > 0 ? arrangement.Rotations : null);
            vm.Status = string.Format(Strings.Get("StIntraySorted"), row.DisplayName);
        }
        catch (ApiActionException ex)
        {
            vm.Status = ex.Message;
        }

        await vm.Checkout.LoadAsync();
    });

    internal void OnCheckoutCompare(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.Api is not { } api ||
            CheckoutRowFrom(sender, vm) is not CheckoutRowViewModel { Item: { } checkout } row)
        {
            return;
        }

        var ccvm = new CompareCheckoutViewModel();
        await ccvm.SetupAsync(api, checkout, row.DisplayName, row.FileExtension, row.StashDownloadUrl);
        await new CompareCheckoutDialog(ccvm).ShowDialog(this);
    });

    // "Beyond Compare …" straight from the row — the same comparison the dialog offers, without opening the
    // dialog first to reach it. A user who works this way wants the external tool, not the inline diff, and
    // making them pass through the diff to get to it is a step that exists only because of how it was built.
    internal void OnCheckoutBeyondCompare(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel { Api: { } api } vm ||
            CheckoutRowFrom(sender, vm) is not CheckoutRowViewModel row)
        {
            return;
        }

        vm.Status = Strings.Get("StOpeningBc");
        vm.Status = await CheckoutDiffLauncher.OpenAsync(api, row.Item?.DownloadUrl, row.FileExtension, row.StashDownloadUrl);
    });

    internal void OnManageAccess(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.Api is not { } api || vm.SelectedItem is not { } node)
        {
            return;
        }

        var mvm = new ManageAccessViewModel();
        await mvm.SetupAsync(api, node.DocumentSelfHref, node.Name);
        await new ManageAccessDialog(mvm).ShowDialog(this);
    });

    internal void OnSaveAs(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedItem is not { IsFolder: false } node)
        {
            return;
        }

        if (node.IsArchiveEntry)
        {
            await SaveArchiveEntryAsync(vm, node);
            return;
        }

        var (url, suggestedFileName) = await vm.GetDownloadInfoAsync(node);
        if (url is null)
        {
            vm.Status = $"'{node.Name}' has no downloadable version.";
            return;
        }

        byte[]? read;
        try
        {
            (suggestedFileName, read) = await SavedFileName.SuggestAsync(url, suggestedFileName);
        }
        catch (Exception ex)
        {
            vm.Status = string.Format(Strings.Get("StErrSaveNamed2"), node.Name, ex.Message);
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save as",
            SuggestedFileName = suggestedFileName,
        });
        if (file is null)
        {
            return; // cancelled
        }

        try
        {
            var bytes = read ?? (await AlcifraApiClient.DownloadAsync(url)).Bytes;
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(bytes);
            vm.Status = $"Saved '{node.Name}' to {file.Path.LocalPath}.";
        }
        catch (Exception ex)
        {
            vm.Status = string.Format(Strings.Get("StErrSaveNamed2"), node.Name, ex.Message);
        }
    });

    // Save the version as a PDF with its annotations embedded as REAL PDF annotations (ADR 1106) — an ephemeral
    // export the Api builds on demand. Enabled like Save-as; where the version has no PDF content, or the tenant's
    // doors refuse plaintext, the rel is absent and the status line says so instead of saving something else.
    internal void OnSaveAnnotatedPdf(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.SelectedItem is not { IsFolder: false } node)
        {
            return;
        }

        var (url, suggestedFileName) = await vm.GetAnnotatedPdfInfoAsync(node);
        if (url is null)
        {
            vm.Status = $"'{node.Name}' has no annotated PDF export (only a PDF version on a tenant that serves plaintext offers one).";
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save as",
            SuggestedFileName = suggestedFileName,
        });
        if (file is null)
        {
            return; // cancelled
        }

        try
        {
            var bytes = (await AlcifraApiClient.DownloadAsync(url)).Bytes;
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(bytes);
            vm.Status = $"Saved '{node.Name}' with its annotations to {file.Path.LocalPath}.";
        }
        catch (Exception ex)
        {
            vm.Status = string.Format(Strings.Get("StErrSaveAnnotations2"), node.Name, ex.Message);
        }
    });

    // References … (context menu, items with references): list the folders that reference this item; opening
    // a row navigates to that folder.
    internal void OnReferences(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.CreateReferencesViewModel() is not { } references)
        {
            return;
        }

        await references.LoadAsync();
        var result = await new ReferencesDialog { DataContext = references }.ShowDialog<ReferencesDialogResult?>(this);
        if (result is not { } r)
        {
            return;
        }

        if (r.Promote)
        {
            await vm.PromotePrimaryLocationAsync(references.DocumentSelfHref, references.ItemId, r.FolderId,
                    r.FolderHref ?? throw new InvalidOperationException("The referencing-folder row advertised no 'open' rel (ADR 0543/0555)."));
        }
        else
        {
            // Open the chosen folder AND select the item for viewing — its real row in the primary location, or its
            // reference (shortcut) row in a referencing folder.
            await vm.OpenFolderAsync(
                r.FolderHref ?? throw new InvalidOperationException("The referencing-folder row advertised no 'open' rel (ADR 0543/0555)."),
                references.ItemId);
        }
    });

    // Go to … (context menu, references only): jump to the referenced item's real home folder.
    internal void OnGoTo(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && vm.SelectedItem is { IsReference: true } node)
        {
            await vm.GoToReferenceAsync(node);
        }
    });

    private void OnIntrayItemDoubleTapped(object? sender, TappedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm)
        {
            await vm.Intray.OpenServerItemCommand.ExecuteAsync(null);
        }
    });

    internal void OnIntrayOpen(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && IntrayItemFrom(sender) is { } item)
        {
            vm.Intray.SelectedServerItem = item;
            await vm.Intray.OpenServerItemCommand.ExecuteAsync(null);
        }
    });

    // File a server-intray item into a folder chosen from the picker.
    internal void OnIntrayFile(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || IntrayItemFrom(sender) is not { } item ||
            vm.CreateFolderPickerViewModel() is not { } picker)
        {
            return;
        }

        await picker.LoadAsync();
        var result = await new FolderPickerDialog { DataContext = picker }.ShowDialog<FilingResult?>(this);
        if (result is null)
        {
            return;
        }

        if (result.Mode == FilingMode.AsVersion)
        {
            await vm.Intray.FileServerItemAsVersionAsync(item, result.TargetId, result.Comment);
        }
        else
        {
            await vm.Intray.FileServerItemAsync(item, result.TargetId, result.Comment);
        }
    });

    // "File multiple items": bulk-file the selected server intray items into one folder (ADR "Bulk-file multiple
    // inbox items").
    internal void OnIntrayFileMultiple(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var items = ServerIntrayList.SelectedItems?.OfType<IntrayItemViewModel>().ToList() ?? [];
        if (items.Count == 0 || vm.CreateBulkFolderPickerViewModel() is not { } picker)
        {
            return;
        }

        await picker.LoadAsync();
        var result = await new FolderPickerDialog { DataContext = picker }.ShowDialog<FilingResult?>(this);
        if (result is not null)
        {
            await vm.FileMultipleServerItemsAsync(items, result.TargetId, result.Comment);
        }
    });

    // A row's context menu hands over its own row as the Tag and means THAT row; a ribbon button hands over
    // nothing and means the whole selection — the same two scopes CheckoutRowFrom resolves for the single-row
    // actions, extended to a list for the verbs that compose (#521).
    private IReadOnlyList<CheckoutRowViewModel> CheckoutRowsFrom(object? sender, MainWindowViewModel vm) =>
        (sender as Control)?.Tag is CheckoutRowViewModel tagged ? [tagged]
        : vm.Checkout.Selection.Count > 0 ? vm.Checkout.Selection
        : vm.Checkout.SelectedRow is { } single ? [single]
        : [];

    // Check in the selection — one document or many; the view-model routes a single row through the single-row
    // path so its wording stays what it was. The optional comment is asked first, ONCE for the whole selection,
    // and becomes each new version's comment; Cancel aborts the check-in (ADR 0952).
    internal void OnCheckoutCheckIn(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var rows = CheckoutRowsFrom(sender, vm);
        if (rows.Count == 0
            || await new CheckInCommentDialog().ShowDialog<string?>(this) is not { } comment)
        {
            return;
        }

        await vm.Checkout.CheckInSelectionAsync(rows, comment.Length == 0 ? null : comment);
    });

    // Discard a checked-out document's changes (ADR "Document check-out / check-in"; ADR 0513) — confirmed, since it
    // abandons the working copy in check-out and releases the lock without creating a new version. For a
    // multi-selection the confirmation names the COUNT, because "are you sure?" without a scope invites a yes
    // to a question the user did not read.
    internal void OnCheckoutDiscard(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm)
        {
            return;
        }

        var rows = CheckoutRowsFrom(sender, vm);
        if (rows.Count > 1)
        {
            var eligible = rows.Count(r => r.CanDiscard);
            if (await new ConfirmDialog(string.Format(Strings.Get("CoBulkDiscardConfirm"), eligible), "Discard").ShowDialog<bool>(this))
            {
                await vm.Checkout.DiscardSelectionAsync(rows);
            }

            return;
        }

        if (rows.FirstOrDefault() is { } row
            && await new ConfirmDialog($"Discard the changes to '{row.Name}' and release the check-out?", "Discard").ShowDialog<bool>(this))
        {
            await vm.Checkout.DiscardAsync(row);
        }
    });

    // Restore / hard-delete ONE recycle-bin row, addressed from the row's context menu via its Tag (#530
    // tranche 1 — the CheckoutRow recipe; the ribbon's selection-scoped twins arrive with the ribbon).
    internal void OnRecycleBinRestore(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && (sender as Control)?.Tag is RecycleBinRowViewModel row)
        {
            await vm.RecycleBin.RestoreCommand.ExecuteAsync(row);
        }
    });

    internal void OnRecycleBinHardDelete(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && (sender as Control)?.Tag is RecycleBinRowViewModel row)
        {
            await vm.RecycleBin.HardDeleteCommand.ExecuteAsync(row);
        }
    });

    // Empty the whole recycle bin — gated behind the "I AGREE" confirmation dialog (ADR "Desktop recycle bin
    // parity"). The per-row hard-delete needs no confirmation; this one is destructive across everything.
    internal void OnRecycleBinHardDeleteAll(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && await new HardDeleteAllDialog().ShowDialog<bool>(this))
        {
            await vm.RecycleBin.HardDeleteAllAsync();
        }
    });

    // Bulk purge of the checked items (ADR "Bulk purge of selected recycle-bin items") — same "I AGREE" gate.
    internal void OnRecycleBinPurgeSelected(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm && await new HardDeleteAllDialog().ShowDialog<bool>(this))
        {
            await vm.RecycleBin.PurgeSelectedAsync();
        }
    });

    // ONE ribbon button, three states (#461): set up credentials, mount, or open what is already mounted.
    //
    // The order matters and is not arbitrary. Already-mounted is checked FIRST and answered locally, so the
    // common case — "show me my documents" — costs no request at all. Only then does it ask the server whether
    // credentials exist, because that is the only question the client cannot answer itself.
    // Copy a deep link for the selected row (#761): the https web-app URL — universally openable, and the
    // alcifra:// handler accepts it too. The context menu selects the row it opened on (the pane's
    // existing contract), so the selection IS the row here.
    internal void OnCopyDeepLink(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel { SelectedItem: { } node } vm
            && GetTopLevel(this)?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(MainWindowViewModel.DeepLinkFor(node));
            vm.Status = Strings.Get("DeepLinkCopied");
        }
    });

    // Paste-a-link navigation (#761) — the receiving half of Copy link, and the fallback that works even
    // where no URL scheme is registered (an unbundled dotnet run).
    internal void OnGoToLink(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel vm
            && await new GoToLinkDialog().ShowDialog<string?>(this) is { Length: > 0 } text)
        {
            await vm.GoToDeepLinkAsync(text);
        }
    });

    // The user's devices (#1970): each one's own password for mail, files, calendars and contacts, replacing the WebDAV
    // and IMAP access dialogs. The WebDAV button's state follows, since a device that reaches files may have come or gone.
    internal void OnOfflineSync(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel vm || vm.CreateOfflineSyncViewModel() is not { } sync)
        {
            return;
        }

        var dialog = new OfflineSyncDialog { DataContext = sync };
        await sync.InitializeAsync();
        await dialog.ShowDialog(this);
    });

    internal void OnManageDevices(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel { Api: { } api } vm)
        {
            await new DevicesDialog(api).ShowDialog(this);
            await vm.RefreshWebDavStateAsync();
            await vm.LoadDemoProfileAsync();   // the demo device may have been changed or revoked
        }
    });

    // The demo's configuration profile (owner, 2026-11-02), saved where the user chooses: AirDrop or mail it to an
    // iPhone or iPad, which offers it under Settings.
    internal void OnSaveDemoProfile(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel { DemoProfileBytes: { } profile })
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = Strings.Get("DemoProfileForIPhone"),
            SuggestedFileName = Alcifra.Presentation.DemoDevice.ProfileFileName,
        });
        if (file is not null)
        {
            await using var stream = await file.OpenWriteAsync();
            await stream.WriteAsync(profile);
        }
    });

    // Enrolling your own credential (ABI 1.3, ADR 0864, #1502): the reader certificate documents and mail are sealed
    // to, the one store since the self-service mail certificate retired (#1970 slice 4).
    internal void OnSelfEnrol(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel { Api: { } api })
        {
            await new SelfEnrolmentDialog(api).ShowDialog(this);
        }
    });

    // The caller's enrolled keys, to see and revoke (#2278, ADR 1083).
    internal void OnMyKeys(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is MainWindowViewModel { Api: { } api })
        {
            await new KeysDialog(api, null, null).ShowDialog(this);
        }
    });

    // The Intray / Check-out tabs' single WebDAV button (ADR "One WebDAV button per tab, deep-linked"). It does
    // the same next-useful-thing the ribbon button does — set up credentials, else mount, else open what is
    // already mounted — with one difference that is the whole point of it being on a tab: when the volume is
    // ALREADY mounted it opens that tab's own folder directly, not the mount root. The user pressed a button on
    // the Intray tab; landing them in the archive root and making them navigate is answering a question they did
    // not ask.
    //
    // The button's Tag names the LEAF inside the personal space ("Intray", "Check-out") — not a whole path. It
    // used to spell out "Personal/Intray", and a personal space is named after its owner (ADR 0671), so the
    // button addressed a folder that does not exist and silently did nothing.
    internal void OnWebDavTabButton(object? sender, RoutedEventArgs e) => Safe.Fire(async () =>
    {
        if (DataContext is not MainWindowViewModel { Api: { } api } vm)
        {
            return;
        }

        await OpenWebDavAtAsync(vm, api, ViewModels.PersonalSpaceTree.WebDavPath(vm.Tree, ((sender as Control)?.Tag as string ?? string.Empty).Trim('/')));
    });

    // Set up credentials, else mount, else open — landing in `subFolder` within the one mount. Shared by the
    // ribbon and both tab buttons so "what does this button do next" is answered in one place; only the folder
    // differs, and that is the tab's own context.
    private async Task OpenWebDavAtAsync(MainWindowViewModel vm, Services.AlcifraApiClient api, string subFolder)
    {
        // Already mounted: go straight to the folder on disk — if it is THIS user's mount. Every user and tenant of the
        // installation mount one address, so the volume may be another account's: then refuse, naming whose (#2053, owner
        // decision), rather than open someone else's archive or eject it behind their back.
        //
        // A volume that no longer answers is no one's to protect: its credentials stopped working (a reset removed the
        // device password, a revoked device), every read fails, and opening a folder in it says "does not exist". It is
        // unmounted and mounted fresh below — the account file that would name its owner cannot be read on it either.
        //
        // THIS account's address (#2128, ADR 1043): each account mounts its own, so another account's volume on the same
        // server is simply a different mount, not this one.
        var devices = await api.Devices.GetAsync();

        // A tenant that refuses plaintext doors offers no files door at all (#2311): say why instead of mounting an
        // address whose first read would be refused. The buttons are disabled too; this is the backstop for any path
        // that reaches the flow anyway.
        if (!devices.FilesAvailable)
        {
            vm.Status = Strings.Get("DvFilesRefusedStrict");
            return;
        }

        var address = devices.Servers.WebDavUrl.TrimEnd('/');
        if (OsFileManager.MountedPathFor(address) is { } dead && !await OsFileManager.MountAnswersAsync(dead, TimeSpan.FromSeconds(5)))
        {
            var unmounted = await OsFileManager.ForceUnmountAsync(dead);
            if (!unmounted.Success)
            {
                vm.Status = string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("MwWebDavDeadMount"), dead, unmounted.Error);
                return;
            }
        }

        if (OsFileManager.MountedPathFor(address) is { } mounted)
        {
            if (OsFileManager.MountAccountOf(mounted) is { } owner && !owner.Is(vm.UserEmail, (await api.GetWhoAmIAsync()).TenantId))
            {
                vm.Status = string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("MwWebDavMountedForOther"), owner.Address);
                return;
            }

            vm.Status = Strings.Get("MwWebDavOpening");
            var target = subFolder.Length == 0
                ? mounted
                : System.IO.Path.Combine(mounted, System.IO.Path.Combine(subFolder.Split('/')));
            var opened = await OsFileManager.OpenLocalFolderAsync(target);

            // Always report the outcome. The ribbon used to discard this result, so a failure left the status
            // line reading "Opening Alcifra …" for ever — which is how a dead button looks from outside.
            vm.Status = opened.Success
                ? Strings.Get("MwWebDavMounted")
                : string.Format(Strings.Get("MwWebDavOpenFailed"), opened.Error);
            return;
        }

        if (!devices.ReachesFiles)
        {
            // No device reaches files yet (owner, 2026-11-01): offer to enrol THIS computer, files only, show its
            // password once, and mount; the system asks for the password, which the person pastes.
            if (await EnrollForFilesAsync(vm, api) is not { } enrolled)
            {
                return;
            }

            devices = enrolled;
        }
        else
        {
            vm.Status = Strings.Get("MwWebDavMounting");
        }

        var result = await MountAsync(devices, subFolder);

        // Refused, and this computer has no device for files (any more): its saved password belongs to a device that is
        // gone. Say so and offer to enrol it again, then mount once more (owner, 2026-11-03).
        if (!result.Success && !devices.Items.Any(d => d.Files && string.Equals(d.Name, Environment.MachineName, StringComparison.OrdinalIgnoreCase)))
        {
            vm.Status = Strings.Get("MwWebDavNoDeviceHere");
            if (await EnrollForFilesAsync(vm, api) is { } again)
            {
                result = await MountAsync(again, subFolder);
            }
        }

        vm.Status = result.Success
            ? Strings.Get("MwWebDavMounted")
            : string.Format(Strings.Get("MwWebDavMountFailed"), result.Error);
        await vm.RefreshWebDavStateAsync();
    }

    // Signed in as THIS user (#2053): without the name, the system answers from what it saved for the server.
    private Task<OsFileManager.OpenResult> MountAsync(Alcifra.ApiClient.DeviceList devices, string subFolder) =>
        OsFileManager.OpenWebDavFolderAsync(devices.Servers.WebDavUrl.TrimEnd('/'), subFolder,
            TryGetPlatformHandle()?.Handle ?? 0, // parents the Windows credential dialog (#820)
            devices.Servers.Username);

    // Enrols this computer for files and forgets what the system saved for the server: that password belongs to a device
    // that no longer reaches files, and macOS would send it silently instead of asking for the new one (owner,
    // 2026-11-03: the system asks, the person pastes). The devices as they are now, or null when declined or refused.
    private async Task<Alcifra.ApiClient.DeviceList?> EnrollForFilesAsync(MainWindowViewModel vm, Services.AlcifraApiClient api)
    {
        if (await EnrolThisComputerAsync(vm, api) is null)
        {
            return null;
        }

        var devices = await api.Devices.GetAsync();
        await OsFileManager.ForgetSavedPasswordAsync(devices.Servers.WebDavUrl, devices.Servers.Username);
        vm.Status = Strings.Get("DvMountPaste");
        return devices;
    }

    // Enrols this computer for files and shows its hand-over; null when the person declines or it is refused (a device of
    // that name already exists, say), in which case the Devices window opens so they can choose.
    private async Task<EnrolledDevice?> EnrolThisComputerAsync(MainWindowViewModel vm, Services.AlcifraApiClient api)
    {
        var name = Environment.MachineName;
        var question = string.Format(System.Globalization.CultureInfo.CurrentCulture, Strings.Get("DvMountEnrol"), name);
        if (!await new ConfirmDialog(question, Strings.Get("DvEnrolTitle")).ShowDialog<bool>(this))
        {
            return null;
        }

        try
        {
            var enrolled = await new DevicesView(api.Devices).EnrolAsync(
                new DeviceRequest(name, Mail: false, Files: true, Calendars: false, Contacts: false, EncryptMail: false));
            await new DeviceHandOverDialog(enrolled).ShowDialog(this);
            await vm.RefreshWebDavStateAsync();
            return enrolled;
        }
        catch (ApiActionException e)
        {
            vm.Status = e.Message;
            await new DevicesDialog(api).ShowDialog(this);
            await vm.RefreshWebDavStateAsync();
            return null;
        }
    }

    // Context-menu twins of the Search toolbar's document group (#530 tranche 8), addressed from the row the
    // menu was opened from via its DataContext (ADR 0559): Preview makes the row THE selection — the selection
    // is what loads the pane — and Go to jumps to the document's location on the Repositories tab.
}
