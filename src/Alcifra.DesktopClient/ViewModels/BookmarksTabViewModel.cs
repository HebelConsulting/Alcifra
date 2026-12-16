using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Alcifra.ApiClient.Bookmarks;
using Alcifra.DesktopClient.Services;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>One bookmark file the caller can read: their own or a shared folder's (#2080).</summary>
public sealed record BookmarkFileRowViewModel(BookmarkFileInfo File)
{
    public Guid Id => File.Id;

    public string Name => File.Name;

    public string FolderName => File.FolderName;

    public bool IsPersonal => File.IsPersonal;

    public bool ReadOnly => !File.CanEdit;
}

/// <summary>One bookmark or folder in the selected file's tree, in the browser's own order and nesting.</summary>
public sealed partial class BookmarkNodeViewModel : ObservableObject
{
    public required string Id { get; init; }

    public required string Title { get; init; }

    public string? Url { get; init; }

    public IReadOnlyList<BookmarkNodeViewModel> Children { get; init; } = [];

    public bool IsFolder => Url is null;

    [ObservableProperty] private bool _isExpanded = true;

    public static BookmarkNodeViewModel From(BookmarkNode node) => new()
    {
        Id = node.Id,
        Title = node.Title,
        Url = node.Url,
        Children = node.IsFolder ? [.. (node.Children ?? []).Select(From)] : [],
    };
}

/// <summary>
/// The desktop Bookmarks tab (#2080, ADR 1062): the bookmark files the caller can read — their own and the shared
/// folders' — and the bookmarks of the selected one, opened in the default browser. Read-only: order and nesting
/// belong to the browser's own sync (owner, 2026-10-27/11-02).
/// </summary>
public sealed partial class BookmarksTabViewModel : ObservableObject
{
    private readonly IShellContext _shell;
    private readonly Func<AlcifraApiClient?> _api;
    private int _loadStamp;
    private bool _selecting;

    public BookmarksTabViewModel(IShellContext shell, Func<AlcifraApiClient?> api)
    {
        _shell = shell;
        _api = api;
    }

    public ObservableCollection<BookmarkFileRowViewModel> Files { get; } = [];

    public ObservableCollection<BookmarkNodeViewModel> Bookmarks { get; } = [];

    [ObservableProperty] private BookmarkFileRowViewModel? _selectedFile;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpen))]
    private BookmarkNodeViewModel? _selectedBookmark;

    [ObservableProperty] private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage))]
    private string _emptyMessage = string.Empty;

    public bool HasMessage => EmptyMessage.Length > 0;

    public bool CanOpen => SelectedBookmark is { IsFolder: false };

    /// <summary>Opens a bookmark's address; the view's system browser by default, and a test's recorder in tests.</summary>
    public Action<string> OpenUrl { get; set; } = SystemBrowser.Open;

    [RelayCommand]
    private Task Load() => LoadAsync();

    /// <summary>Loads the bookmark files (making the personal one on first use, as the browser's first sync does).</summary>
    public async Task LoadAsync()
    {
        if (_api() is not { } api || api.IsArchive)
        {
            Reset();
            return;
        }

        IsLoading = true;
        try
        {
            var remote = new BookmarksClient(api.Core);
            var files = await BookmarkSync.FilesAsync(remote, CancellationToken.None);
            var keepId = SelectedFile?.Id;
            Files.Clear();
            foreach (var file in files
                .OrderBy(f => f.IsPersonal ? 0 : 1)
                .ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(f => f.FolderName, StringComparer.CurrentCultureIgnoreCase))
            {
                Files.Add(new BookmarkFileRowViewModel(file));
            }

            EmptyMessage = string.Empty;
            var target = Files.FirstOrDefault(f => f.Id == keepId)
                ?? Files.FirstOrDefault(f => f.IsPersonal)
                ?? Files.FirstOrDefault();
            await SelectFileAsync(target);
        }
        catch (Exception e)
        {
            EmptyMessage = string.Format(Strings.Get("StErrLoad"), e.Message);
            _shell.Report(EmptyMessage);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>Selects one file and loads its bookmarks.</summary>
    public async Task SelectFileAsync(BookmarkFileRowViewModel? row)
    {
        _selecting = true;
        try
        {
            SelectedFile = row;
        }
        finally
        {
            _selecting = false;
        }

        await LoadFileAsync(row);
    }

    partial void OnSelectedFileChanged(BookmarkFileRowViewModel? value)
    {
        if (!_selecting)
        {
            Services.Safe.Fire(() => LoadFileAsync(value));
        }
    }

    [RelayCommand]
    private void OpenSelected() => Open(SelectedBookmark);

    /// <summary>Opens a bookmark in the system browser, refusing anything that is not a web address.</summary>
    public void Open(BookmarkNodeViewModel? node)
    {
        if (node is null || node.IsFolder)
        {
            return;
        }

        if (!Uri.TryCreate(node.Url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            _shell.Report(Strings.Get("MobBookmarkNoOpen"));
            return;
        }

        OpenUrl(node.Url!);
    }

    /// <summary>Forgets the loaded files and bookmarks (sign-out).</summary>
    public void Reset()
    {
        Interlocked.Increment(ref _loadStamp);
        _selecting = true;
        try
        {
            Files.Clear();
            Bookmarks.Clear();
            SelectedFile = null;
            SelectedBookmark = null;
            EmptyMessage = string.Empty;
        }
        finally
        {
            _selecting = false;
        }
    }

    private async Task LoadFileAsync(BookmarkFileRowViewModel? row)
    {
        var stamp = Interlocked.Increment(ref _loadStamp);
        SelectedBookmark = null;
        Bookmarks.Clear();
        if (row is null)
        {
            EmptyMessage = Files.Count == 0 ? Strings.Get("MobBookmarkNone") : string.Empty;
            return;
        }

        if (_api() is not { } api)
        {
            return;
        }

        IsLoading = true;
        try
        {
            var remote = new BookmarksClient(api.Core);
            var tree = row.File.HasContent
                ? BookmarkHtml.Parse(await remote.ReadAsync(row.File, CancellationToken.None))
                : [];
            // A shared file is written by colleagues: only web addresses are offered from it (ADR 1062).
            if (!row.IsPersonal)
            {
                tree = BookmarkTree.WebAddressesOnly(tree);
            }

            if (stamp != _loadStamp)
            {
                return;
            }

            foreach (var node in tree)
            {
                Bookmarks.Add(BookmarkNodeViewModel.From(node));
            }

            EmptyMessage = Bookmarks.Count == 0 ? Strings.Get("MobBookmarkEmpty") : string.Empty;
        }
        catch (Exception e)
        {
            if (stamp == _loadStamp)
            {
                Bookmarks.Clear();
                EmptyMessage = string.Format(Strings.Get("StErrLoad"), e.Message);
                _shell.Report(EmptyMessage);
            }
        }
        finally
        {
            if (stamp == _loadStamp)
            {
                IsLoading = false;
            }
        }
    }
}
