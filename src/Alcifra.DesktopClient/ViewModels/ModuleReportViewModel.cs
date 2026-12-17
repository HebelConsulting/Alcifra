using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Alcifra.ApiClient;
using Alcifra.Localization;

namespace Alcifra.DesktopClient.ViewModels;

/// <summary>
/// A live module report in the preview pane (ABI 2.7, ADR 1175; #2826): the module's columns, rows, filters, search,
/// sort, pager, sums and downloads, and the Go-to action each row's target document carries — the desktop's twin of
/// the web's <c>ModuleReportView</c>.
/// </summary>
public sealed partial class ModuleReportViewModel : ObservableObject
{
    private readonly string _href;
    private readonly Func<string, IReadOnlyDictionary<string, string>, Task<ModuleReportInfo?>> _load;
    private readonly Func<string, Task<ModuleReportDownload?>> _download;
    private readonly Func<Guid, Guid?, Task> _goTo;
    private readonly Dictionary<string, string> _filters = new(StringComparer.OrdinalIgnoreCase);
    private string _search = string.Empty;
    private string? _sortKey;
    private bool _sortDescending;
    private int _page = 1;
    private int _pageSize = 100;

    [ObservableProperty] private ModuleReportInfo? _report;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _failed;

    /// <summary>The refusal shown after a failed download (the module's localized sentence), or null.</summary>
    [ObservableProperty] private string? _downloadError;

    public ModuleReportViewModel(
        string href,
        Func<string, IReadOnlyDictionary<string, string>, Task<ModuleReportInfo?>> load,
        Func<string, Task<ModuleReportDownload?>> download,
        Func<Guid, Guid?, Task> goTo)
    {
        _href = href;
        _load = load;
        _download = download;
        _goTo = goTo;
    }

    public async Task LoadAsync()
    {
        DownloadError = null;
        IsLoading = true;
        Failed = false;
        try
        {
            var report = await _load(Url(), new Dictionary<string, string>(_filters, StringComparer.OrdinalIgnoreCase));
            if (report is null)
            {
                Failed = true;
                Report = null;
                return;
            }

            Report = report;
            _filters.Clear();
            foreach (var filter in report.Filters)
            {
                if (filter.SelectedValue is { Length: > 0 } selected)
                {
                    _filters[filter.Key] = selected;
                }
            }

            _search = report.Search ?? string.Empty;
            _sortKey = report.SortKey;
            _sortDescending = report.SortDescending;
            _page = report.Page < 1 ? 1 : report.Page;
            _pageSize = report.PageSize < 1 ? 100 : report.PageSize;
        }
        catch (Exception)
        {
            Failed = true;
            Report = null;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private string Url()
    {
        var parts = new List<string>();
        foreach (var kv in _filters
            .Where(kv => kv.Value.Length > 0)
            .OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            parts.Add($"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}");
        }

        if (_search.Length > 0)
        {
            parts.Add($"q={Uri.EscapeDataString(_search)}");
        }

        if (!string.IsNullOrEmpty(_sortKey))
        {
            parts.Add($"sort={Uri.EscapeDataString(_sortKey)}");
            parts.Add($"order={(_sortDescending ? "desc" : "asc")}");
        }

        if (_page > 1)
        {
            parts.Add($"page={_page}");
        }

        if (_pageSize > 0 && _pageSize != 100)
        {
            parts.Add($"pageSize={_pageSize}");
        }

        return parts.Count == 0 ? _href : $"{_href}?{string.Join('&', parts)}";
    }

    public async Task SelectFilterAsync(string key, string value)
    {
        _filters[key] = value;
        _page = 1;
        await LoadAsync();
    }

    public async Task SearchAsync(string text)
    {
        var value = (text ?? string.Empty).Trim();
        if (string.Equals(value, _search, StringComparison.Ordinal) && _page == 1)
        {
            return;
        }

        _search = value;
        _page = 1;
        await LoadAsync();
    }

    public async Task ToggleSortAsync(ModuleReportColumnInfo column)
    {
        if (!column.IsSortable)
        {
            return;
        }

        if (string.Equals(_sortKey, column.Key, StringComparison.Ordinal))
        {
            _sortDescending = !_sortDescending;
        }
        else
        {
            _sortKey = column.Key;
            _sortDescending = false;
        }

        _page = 1;
        await LoadAsync();
    }

    public async Task GoToPageAsync(int page)
    {
        if (Report is not { } report)
        {
            return;
        }

        var pageSize = Math.Max(1, report.PageSize);
        var pages = Math.Max(1, (Math.Max(0, report.TotalRows) + pageSize - 1) / pageSize);
        var target = Math.Clamp(page, 1, pages);
        if (target == _page)
        {
            return;
        }

        _page = target;
        await LoadAsync();
    }

    public async Task GoToAsync(ModuleReportRowInfo row)
    {
        if (row.CanOpenTarget && row.TargetDocumentId is { } documentId)
        {
            await _goTo(documentId, row.TargetParentId);
        }
    }

    /// <summary>Opens a report download, refusing locally where the server marked it unavailable (ABI 2.10, ADR 1200).</summary>
    public Task<ModuleReportDownload?> OpenDownloadAsync(ModuleReportDownloadInfo download)
    {
        if (!download.IsEnabled)
        {
            DownloadError = download.DisabledReason;
            return Task.FromResult<ModuleReportDownload?>(null);
        }

        return OpenDownloadAsync(download.Href);
    }

    public async Task<ModuleReportDownload?> OpenDownloadAsync(string href)
    {
        DownloadError = null;
        IsBusy = true;
        try
        {
            if (await _download(href) is { } download)
            {
                return download;
            }

            DownloadError = Strings.Get("ReportDownloadFailed");
            return null;
        }
        catch (ApiActionException exception)
        {
            // A refused download — e.g. DATEV EXTF missing its configuration or tax-rate groups — carries the
            // module's localized sentence; show it instead of doing nothing (the file dialog never opens on a refusal).
            DownloadError = exception.Message;
            return null;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            DownloadError = Strings.Get("ReportDownloadFailed");
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
