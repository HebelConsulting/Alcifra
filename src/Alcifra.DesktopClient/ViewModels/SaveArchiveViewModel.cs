using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Alcifra.ApiClient;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;
using Alcifra.Presentation;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>The save-archive dialog's outcome (#2633): the ticked roots — the first its primary anchor (the endpoint's
/// path) — and the primary's own document address, from the node's advertised rels (ADR 0543).</summary>
/// <param name="Filter">The optional filter in the shared grammar (#2633): refines what inside the ticked subtrees
/// travels; the folders themselves always do. Null saves everything.</param>
public sealed record SaveArchiveSelection(Guid PrimaryId, string PrimaryName, string PrimaryDocumentHref, IReadOnlyList<Guid> AdditionalIds, string? Filter = null, bool ActiveOnly = false, bool IncludePermissions = false);

/// <summary>
/// The save-archive picker (#2633, owner decision 2026-12-06): the workbench's filing roots as a checkbox tree, the
/// node the dialog was raised on pre-checked and its branch expanded, and every ticked subtree saved into ONE signed
/// <c>.alcifra</c>.
/// </summary>
/// <remarks>
/// The SAME roots the tree and the move picker show (ADR 0689), built from <see cref="FilingRoots"/> — never
/// re-derived — and reached through advertised rels (ADR 0543), the children loader shared with the picker's shape.
/// A ticked node takes everything beneath it; ticking a parent ticks its descendants and holds their boxes read-only
/// while the parent stays ticked (#2895), so the display reads as the subtree the export takes. Unticking the parent
/// clears and releases them; to exclude one, untick the parent and tick the wanted children. The raised node is
/// ALWAYS part of the export even if the tree could not reveal it: the caller unions it in, because it is what the
/// user was looking at.
/// </remarks>
public sealed partial class SaveArchiveViewModel : ObservableObject
{
    private readonly AlcifraApiClient _api;
    private readonly Guid _raisedId;
    private readonly string _raisedName;
    private readonly LinkMap? _raisedLinks;

    // The raised node's path, root first — filled by ResolveRevealAsync so the branch can be opened and ticked.
    private readonly List<Guid> _reveal = [];
    private Task? _loading;

    public SaveArchiveViewModel(AlcifraApiClient api, Guid raisedId, string raisedName, LinkMap? raisedLinks, bool forExport = false)
    {
        (_api, _raisedId, _raisedName, _raisedLinks, ForExport) = (api, raisedId, raisedName, raisedLinks, forExport);
    }

    /// <summary>Export mode (#3155): the same tree, filter and saved filters, loading every tenant repository
    /// through the CanExport-gated `scope=export` listings and offering the export's own options.</summary>
    public bool ForExport { get; }

    public bool IsExport => ForExport;

    public string Title => ForExport ? Strings.Get("HomeExport").TrimEnd('…') : Strings.Get("CtxSaveArchive").TrimEnd('…');

    private bool _activeOnly;

    /// <summary>Export mode: only the active version of each document travels (else all versions).</summary>
    public bool ActiveOnly
    {
        get => _activeOnly;
        set
        {
            if (SetProperty(ref _activeOnly, value))
            {
                OnPropertyChanged(nameof(AllVersions));
            }
        }
    }

    /// <summary>The radio partner of <see cref="ActiveOnly"/>; writing true clears it.</summary>
    public bool AllVersions
    {
        get => !_activeOnly;
        set
        {
            if (value)
            {
                ActiveOnly = false;
            }
        }
    }

    private bool _includePermissions;

    /// <summary>Export mode: carry the documents' own ACL grants in the archive.</summary>
    public bool IncludePermissions
    {
        get => _includePermissions;
        set => SetProperty(ref _includePermissions, value);
    }

    public ObservableCollection<TreeNodeViewModel> Roots { get; } = [];

    /// <summary>Whether there is anything to save — a tick somewhere (the ticks ARE the selection), and a filter
    /// that parses (an invalid one is refused before a request, by the SAME shared parser the server uses).</summary>
    public bool CanSave => CheckedNodes.Count > 0 && FilterProblem is null;

    private string _filterText = string.Empty;

    /// <summary>The optional filter, in the shared grammar (#2633): validated live by the one parser both sides use.</summary>
    public string FilterText
    {
        get => _filterText;
        set
        {
            if (SetProperty(ref _filterText, value))
            {
                OnPropertyChanged(nameof(FilterProblem));
                OnPropertyChanged(nameof(FilterInvalid));
                OnPropertyChanged(nameof(FilterInvalidMessage));
                OnPropertyChanged(nameof(CanSave));
            }
        }
    }

    /// <summary>The parser's refusal, or null when the text is empty or valid.</summary>
    public string? FilterProblem =>
        string.IsNullOrWhiteSpace(FilterText) || DocumentFilterText.TryParse(FilterText, out _, out var problem) ? null : problem;

    public bool FilterInvalid => FilterProblem is not null;

    // ---- Saved filters (#2633 slice 3): a saved SEARCH carrying the canonical filter text (owner decision
    // 2026-12-08 — extend SavedSearch, not a second saved-X concept). ---- 

    /// <summary>One saved filter as the picker shows it: the saved search's name and the filter it carries.</summary>
    public sealed record SavedFilterItem(string Name, string Filter);

    public ObservableCollection<SavedFilterItem> SavedFilters { get; } = [];

    private string _saveFilterName = string.Empty;

    /// <summary>The name a new saved filter is filed under.</summary>
    public string SaveFilterName
    {
        get => _saveFilterName;
        set
        {
            if (SetProperty(ref _saveFilterName, value))
            {
                OnPropertyChanged(nameof(CanSaveFilter));
            }
        }
    }

    /// <summary>Whether the current filter can be saved: it parses, and it has a name.</summary>
    public bool CanSaveFilter => FilterProblem is null && !string.IsNullOrWhiteSpace(FilterText) && !string.IsNullOrWhiteSpace(SaveFilterName);

    private SavedFilterItem? _selectedSavedFilter;

    /// <summary>Choosing a saved filter fills the field; the ONE parser validates it like typed text.</summary>
    public SavedFilterItem? SelectedSavedFilter
    {
        get => _selectedSavedFilter;
        set
        {
            if (SetProperty(ref _selectedSavedFilter, value) && value is not null)
            {
                FilterText = value.Filter;
            }
        }
    }

    private string? _savedFilterStatus;

    /// <summary>What the last save said — saved, or the server's reason (a name already taken).</summary>
    public string? SavedFilterStatus
    {
        get => _savedFilterStatus;
        private set => SetProperty(ref _savedFilterStatus, value);
    }

    /// <summary>The saved searches that carry a filter, for the picker; a plain saved search is not one.</summary>
    public async Task LoadSavedFiltersAsync()
    {
        try
        {
            foreach (var search in await _api.Search.GetSavedSearchesAsync())
            {
                if (SavedFilterQuery.FilterOf(search.QueryString) is { } filter
                    && !SavedFilters.Any(existing => string.Equals(existing.Name, search.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    SavedFilters.Add(new SavedFilterItem(search.Name, filter));
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ApiActionException or InvalidOperationException)
        {
            // The picker is an aid: failing to list saved filters never blocks saving an archive.
            Services.AppExceptions.Report(e);
        }
    }

    /// <summary>Saves the current filter as a saved search (sharing is the saved-search feature's own business).</summary>
    public async Task SaveFilterAsync()
    {
        if (!CanSaveFilter || !DocumentFilterText.TryParse(FilterText, out var tree, out _))
        {
            return;
        }

        try
        {
            await _api.Search.SaveSearchAsync(SaveFilterName.Trim(), SavedFilterQuery.QueryFor(DocumentFilterText.Format(tree)));
            SavedFilterStatus = Strings.Get("SaveArchiveFilterSaved");
            SaveFilterName = string.Empty;
            await LoadSavedFiltersAsync();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ApiActionException or InvalidOperationException)
        {
            SavedFilterStatus = e.Message;
        }
    }

    public string? FilterInvalidMessage =>
        FilterProblem is { } problem ? string.Format(Strings.Get("SaveArchiveFilterInvalid"), problem) : null;

    /// <summary>The top-most ticked nodes, in tree order; the first becomes the archive's primary anchor (the
    /// endpoint's path). A ticked parent already stands for its subtree, so its read-only descendants are not
    /// repeated as separate anchors.</summary>
    public IReadOnlyList<TreeNodeViewModel> CheckedNodes => [.. Anchors(Roots)];

    /// <summary>The ids of the top-most ticked nodes.</summary>
    public IReadOnlyList<Guid> CheckedIds => [.. CheckedNodes.Select(node => node.Id).Distinct()];

    /// <summary>
    /// What the dialog commits: the ticks in tree order, the first as the primary anchor. Null with nothing ticked —
    /// asked of the same list the commit uses, so the button and the outcome cannot disagree (the picker's rule).
    /// </summary>
    public SaveArchiveSelection? BuildSelection()
    {
        if (CheckedNodes is not [var primary, ..])
        {
            return null;
        }

        // The filter rides NORMALISED (the formatter's spelling), so what the user sees accepted is what is sent.
        var filter = FilterProblem is null && !string.IsNullOrWhiteSpace(FilterText)
            && DocumentFilterText.TryParse(FilterText, out var tree, out _)
                ? DocumentFilterText.Format(tree)
                : null;
        return new SaveArchiveSelection(primary.Id, primary.Name, primary.DocumentSelfHref,
            [.. CheckedNodes.Skip(1).Select(node => node.Id)], filter,
            ActiveOnly: ForExport && ActiveOnly,
            IncludePermissions: ForExport && IncludePermissions);
    }

    /// <summary>Fills the roots and reveals the raised node, once — the dialog fills itself when it opens.</summary>
    public Task LoadAsync() => _loading ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        try
        {
            var personal = await _api.Profile.GetPersonalRepositoryAsync();
            var shared = ForExport
                ? await _api.Documents.GetRepositoriesForExportAsync()
                : await _api.Documents.GetRepositoriesAsync();
            foreach (var root in FilingRoots.Compose(personal, shared, r => r.Name))
            {
                // The personal space's root expands although the picker never offered it as a target (ADR 0689):
                // here it IS a valid one — the copy is the user's own.
                var node = new TreeNodeViewModel(root.Node.Id, root.Node.Name,
                    root.Node.HasSubfolders || !root.Selectable, ChildrenAsync,
                    isPersonal: !root.Selectable, links: root.Node.Links, canCreateChildren: root.Node.CanCreateChildren, personalKind: root.Node.PersonalKind);
                Subscribe(node);
                Roots.Add(node);
            }

            if (_raisedId != Guid.Empty)
            {
                await ResolveRevealAsync();
            }

            if (_reveal.Count > 0 && Roots.FirstOrDefault(root => root.Id == _reveal[0]) is { } top)
            {
                await RevealAsync(top, 0);
            }
            else
            {
                // The path could not be placed among the roots (a server older than the `parent` rel, a failed
                // hop): the raised node still stands as a ticked root of its own, so the starting point is never
                // silently lost — and the user can untick it like any other.
                AddFallbackRoot();
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or ApiActionException)
        {
            // The caller's notice shows what failed; an empty picker with the raised node still exports it.
            Services.AppExceptions.Report(e);
        }

        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanSelectAllSharedRepositories));
    }

    /// <summary>Whether the picker lists any shared repository to tick in one go.</summary>
    public bool CanSelectAllSharedRepositories => Roots.Any(root => !root.IsPersonal);

    /// <summary>The export picker's shortcut (#3155): tick every shared repository; the personal space stays its
    /// own tick because it is the caller's own content, not a shared repository.</summary>
    public void SelectAllSharedRepositories()
    {
        foreach (var root in Roots.Where(root => !root.IsPersonal))
        {
            root.IsChecked = true;
        }

        OnPropertyChanged(nameof(CanSave));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> ChildrenAsync(TreeNodeViewModel node)
    {
        var children = ForExport
            ? await _api.Documents.GetFolderChildrenForExportAsync(node.Href("children"))
            : await _api.Documents.GetFolderChildrenAsync(node.Href("children"));
        return [.. children
            .Where(child => child.IsFolder) // folders only, by mask (#1708) — an archive root is a folder
            .Select(child =>
            {
                var childNode = new TreeNodeViewModel(child.Id, child.Name, child.HasSubfolders, ChildrenAsync,
                    links: child.Links, canCreateChildren: child.CanCreateChildren, personalKind: child.PersonalKind);

                // Children loaded AFTER the parent was ticked arrive ticked and read-only too, so expanding a
                // ticked folder never shows an empty box where the export takes the subtree (#2895).
                if (node.IsChecked)
                {
                    childNode.IsCheckedReadOnly = true;
                    childNode.IsChecked = true;
                }

                Subscribe(childNode);
                return childNode;
            })];
    }

    private void Subscribe(TreeNodeViewModel node) => node.PropertyChanged += OnNodeChanged;

    // A tick on a parent takes its loaded descendants with it and holds them read-only while the parent stays
    // ticked; unticking the parent clears and releases them. Children loaded later inherit the state in
    // ChildrenAsync. A guard keeps the descendants' own change notifications from re-entering the cascade.
    private bool _cascading;

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TreeNodeViewModel.IsChecked) || sender is not TreeNodeViewModel node || _cascading)
        {
            return;
        }

        Cascade(node, node.IsChecked);
        OnPropertyChanged(nameof(CanSave));
    }

    private void Cascade(TreeNodeViewModel node, bool included)
    {
        _cascading = true;
        try
        {
            foreach (var descendant in Walk(node.Children))
            {
                descendant.IsCheckedReadOnly = included;
                descendant.IsChecked = included;
            }
        }
        finally
        {
            _cascading = false;
        }
    }

    // The raised node's path, root first: the row advertises its own address and, when it has a parent, a `parent`
    // rel. The ids are READ off the advertised hrefs (never composed from a template); a hop that fails or repeats
    // ends the walk, leaving the raised node itself to be checked (or simply included by the caller).
    private async Task ResolveRevealAsync()
    {
        _reveal.Clear();
        _reveal.Add(_raisedId);
        if (_raisedId == Guid.Empty)
        {
            return;
        }

        var links = _raisedLinks;
        if (links is null || !links.Has("parent"))
        {
            if ((links?.Href("document") ?? links?.Href("self")) is not { } own)
            {
                return;
            }

            try
            {
                links = await _api.Documents.GetDocumentLinksAsync(own);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or ApiActionException)
            {
                return;
            }
        }

        for (var hops = 0; hops < 256 && links?.Href("parent") is { } parentHref; hops++)
        {
            if (IdFromHref(parentHref) is not { } parentId || _reveal.Contains(parentId))
            {
                break;
            }

            _reveal.Insert(0, parentId);
            try
            {
                links = await _api.Documents.GetDocumentLinksAsync(parentHref);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or ApiActionException)
            {
                break;
            }
        }
    }

    private void AddFallbackRoot()
    {
        if (_raisedId == Guid.Empty || Roots.Any(root => root.Id == _raisedId))
        {
            return;
        }

        // The raised ROW's links come along: they are how the save resolves the document and its offlineArchive rel.
        var node = new TreeNodeViewModel(_raisedId, _raisedName, false, null, links: _raisedLinks) { IsChecked = true };
        Subscribe(node);
        Roots.Insert(0, node);
    }

    private static Guid? IdFromHref(string href) =>
        href.Split('?', '#')[0].TrimEnd('/').Split('/').LastOrDefault() is { } last && Guid.TryParse(last, out var id)
            ? id
            : null;

    // Opens the branch down to the raised node and ticks it.
    private async Task RevealAsync(TreeNodeViewModel node, int index)
    {
        if (index == _reveal.Count - 1)
        {
            node.IsChecked = true;
            return;
        }

        await node.EnsureExpandedAsync();
        if (node.Children.FirstOrDefault(child => child.Id == _reveal[index + 1]) is { } next)
        {
            await RevealAsync(next, index + 1);
        }
    }

    private static IEnumerable<TreeNodeViewModel> Walk(IEnumerable<TreeNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            // The lazy placeholder is ONE shared instance across every unexpanded node, so it must never be
            // ticked or walked as a folder: ticking it would mark every unopened branch's placeholder checked.
            if (node.IsPlaceholder)
            {
                continue;
            }

            yield return node;
            foreach (var descendant in Walk(node.Children))
            {
                yield return descendant;
            }
        }
    }

    // The top-most ticked nodes: a ticked parent already stands for its whole subtree.
    private static IEnumerable<TreeNodeViewModel> Anchors(IEnumerable<TreeNodeViewModel> nodes)
    {
        foreach (var node in nodes)
        {
            if (node.IsPlaceholder)
            {
                continue;
            }

            if (node.IsChecked)
            {
                yield return node;
                continue;
            }

            foreach (var descendant in Anchors(node.Children))
            {
                yield return descendant;
            }
        }
    }
}
