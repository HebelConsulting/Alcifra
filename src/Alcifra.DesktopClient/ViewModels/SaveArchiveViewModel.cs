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
public sealed record SaveArchiveSelection(Guid PrimaryId, string PrimaryName, string PrimaryDocumentHref, IReadOnlyList<Guid> AdditionalIds);

/// <summary>
/// The save-archive picker (#2633, owner decision 2026-12-06): the workbench's filing roots as a checkbox tree, the
/// node the dialog was raised on pre-checked and its branch expanded, and every ticked subtree saved into ONE signed
/// <c>.alcifra</c>.
/// </summary>
/// <remarks>
/// The SAME roots the tree and the move picker show (ADR 0689), built from <see cref="FilingRoots"/> — never
/// re-derived — and reached through advertised rels (ADR 0543), the children loader shared with the picker's shape.
/// A ticked node takes everything beneath it; ticking a parent unticks its descendants, so the tick reads as the
/// selection it is (the server collapses overlaps anyway). The raised node is ALWAYS part of the export even if the
/// tree could not reveal it: the caller unions it in, because it is what the user was looking at.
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

    public SaveArchiveViewModel(AlcifraApiClient api, Guid raisedId, string raisedName, LinkMap? raisedLinks)
    {
        (_api, _raisedId, _raisedName, _raisedLinks) = (api, raisedId, raisedName, raisedLinks);
    }

    public string Title => Strings.Get("CtxSaveArchive").TrimEnd('…');

    public ObservableCollection<TreeNodeViewModel> Roots { get; } = [];

    /// <summary>Whether there is anything to save — a tick somewhere: the ticks ARE the selection.</summary>
    public bool CanSave => CheckedNodes.Count > 0;

    /// <summary>The ticked nodes, in tree order; the first becomes the archive's primary anchor (the endpoint's path).</summary>
    public IReadOnlyList<TreeNodeViewModel> CheckedNodes => [.. Walk(Roots).Where(node => node.IsChecked)];

    /// <summary>The ids of every ticked node.</summary>
    public IReadOnlyList<Guid> CheckedIds => [.. CheckedNodes.Select(node => node.Id).Distinct()];

    /// <summary>
    /// What the dialog commits: the ticks in tree order, the first as the primary anchor. Null with nothing ticked —
    /// asked of the same list the commit uses, so the button and the outcome cannot disagree (the picker's rule).
    /// </summary>
    public SaveArchiveSelection? BuildSelection() => CheckedNodes is [var primary, ..]
        ? new SaveArchiveSelection(primary.Id, primary.Name, primary.DocumentSelfHref, [.. CheckedNodes.Skip(1).Select(node => node.Id)])
        : null;

    /// <summary>Fills the roots and reveals the raised node, once — the dialog fills itself when it opens.</summary>
    public Task LoadAsync() => _loading ??= LoadCoreAsync();

    private async Task LoadCoreAsync()
    {
        try
        {
            var personal = await _api.Profile.GetPersonalRepositoryAsync();
            var shared = await _api.Documents.GetRepositoriesAsync();
            foreach (var root in FilingRoots.Compose(personal, shared, r => r.Name))
            {
                // The personal space's root expands although the picker never offered it as a target (ADR 0689):
                // here it IS a valid one — the copy is the user's own.
                var node = new TreeNodeViewModel(root.Node.Id, root.Node.Name,
                    root.Node.HasSubfolders || !root.Selectable, ChildrenAsync,
                    isPersonal: !root.Selectable, links: root.Node.Links, canCreateChildren: root.Node.CanCreateChildren);
                Subscribe(node);
                Roots.Add(node);
            }

            await ResolveRevealAsync();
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
    }

    private async Task<IEnumerable<TreeNodeViewModel>> ChildrenAsync(TreeNodeViewModel node)
    {
        var children = await _api.Documents.GetChildrenAsync(node.Href("children"));
        return [.. children
            .Where(child => child.IsFolder) // folders only, by mask (#1708) — an archive root is a folder
            .Select(child =>
            {
                var childNode = new TreeNodeViewModel(child.Id, child.Name, child.HasSubfolders, ChildrenAsync,
                    links: child.Links, canCreateChildren: child.CanCreateChildren);
                Subscribe(childNode);
                return childNode;
            })];
    }

    // A tick on a parent clears its descendants' ticks: the selection reads as the subtrees it is, and the server's
    // own collapse (an anchor inside another's subtree adds nothing) then only confirms what the dialog showed.
    private void Subscribe(TreeNodeViewModel node) => node.PropertyChanged += OnNodeChanged;

    private void OnNodeChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TreeNodeViewModel.IsChecked) || sender is not TreeNodeViewModel node)
        {
            return;
        }

        if (node.IsChecked)
        {
            foreach (var descendant in Walk(node.Children))
            {
                descendant.IsChecked = false;
            }
        }

        OnPropertyChanged(nameof(CanSave));
    }

    // The raised node's path, root first: the row advertises its own address and, when it has a parent, a `parent`
    // rel. The ids are READ off the advertised hrefs (never composed from a template); a hop that fails or repeats
    // ends the walk, leaving the raised node itself to be checked (or simply included by the caller).
    private async Task ResolveRevealAsync()
    {
        _reveal.Clear();
        _reveal.Add(_raisedId);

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
            yield return node;
            foreach (var descendant in Walk(node.Children))
            {
                yield return descendant;
            }
        }
    }
}
