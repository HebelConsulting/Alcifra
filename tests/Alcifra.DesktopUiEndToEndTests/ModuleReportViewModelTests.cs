using Alcifra.ApiClient;
using Alcifra.DesktopClient.ViewModels;

namespace Alcifra.UiEndToEndTests;

// The desktop's module-report view model (#2826, ABI 2.7, ADR 1175): filter, search, sort and page changes reload
// through the report's own href with a query (ADR 0557), Go-to is gated by the caller's right on the target, and a
// failed load shows the error state.
public class ModuleReportViewModelTests
{
    private static ModuleReportInfo Sample(
        string? selected = null,
        bool canOpen = true,
        int page = 1,
        int pageSize = 100,
        int totalRows = 1,
        string? sortKey = null,
        bool sortDescending = false,
        string? search = null,
        string? searchLabel = null) => new(
        [
            new ModuleReportColumnInfo("document", "Document", "text", true),
            new ModuleReportColumnInfo("amount", "Amount", "decimal", false) { IsSortable = true },
        ],
        [new ModuleReportRowInfo(new string?[] { "Target document", "10.00" }, canOpen ? Guid.NewGuid() : null, null, canOpen)],
        [new ModuleReportRowInfo(new string?[] { "Sum", "10.00" }, null, null, false)],
        [],
        [new ModuleReportFilterInfo("period", "Period", [new ModuleReportFilterOptionInfo("all", "Entire year"), new ModuleReportFilterOptionInfo("first", "First half")], selected ?? "all")],
        [new ModuleReportDownloadInfo("csv", "Download CSV", "/api/documents/x/report/download?format=csv")])
        {
            TotalRows = totalRows,
            Page = page,
            PageSize = pageSize,
            SortKey = sortKey,
            SortDescending = sortDescending,
            Search = search,
            SearchLabel = searchLabel,
        };

    [Fact]
    public async Task A_filter_change_reloads_through_the_report_href_with_the_query_appended()
    {
        var calls = new List<(string Href, IReadOnlyDictionary<string, string> Filters)>();
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (href, filters) =>
            {
                calls.Add((href, filters));
                return Task.FromResult<ModuleReportInfo?>(Sample(filters.GetValueOrDefault("period") ?? "all"));
            },
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        await subject.SelectFilterAsync("period", "first");

        Assert.Equal("/api/documents/x/report", calls[0].Href);
        Assert.Equal("/api/documents/x/report?period=first", calls[1].Href);
        Assert.Equal("first", subject.Report?.Filters[0].SelectedValue);
    }

    [Fact]
    public async Task Search_reloads_with_q_and_resets_to_the_first_page()
    {
        var calls = new List<string>();
        var call = 0;
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (href, _) =>
            {
                calls.Add(href);
                call++;
                return Task.FromResult<ModuleReportInfo?>(call == 1
                    ? Sample(page: 2, totalRows: 250, searchLabel: "Search")
                    : Sample(page: 1, totalRows: 250, searchLabel: "Search", search: "Acme"));
            },
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        Assert.Equal(2, subject.Report!.Page);

        await subject.SearchAsync(" Acme ");

        Assert.Equal("/api/documents/x/report", calls[0]);
        Assert.Contains("q=Acme", calls[1]);
        Assert.DoesNotContain("page=2", calls[1]);
        Assert.Equal("Acme", subject.Report!.Search);
    }

    [Fact]
    public async Task A_sortable_column_header_toggles_the_order_and_reloads()
    {
        var calls = new List<string>();
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (href, _) =>
            {
                calls.Add(href);
                return Task.FromResult<ModuleReportInfo?>(Sample(sortKey: "amount", sortDescending: href.Contains("order=desc")));
            },
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        await subject.ToggleSortAsync(subject.Report!.Columns[1]);

        Assert.Contains("sort=amount&order=desc", calls[1]);
        Assert.True(subject.Report!.SortDescending);
    }

    [Fact]
    public async Task The_pager_requests_the_next_page_and_keeps_the_filters()
    {
        var calls = new List<string>();
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (href, _) =>
            {
                calls.Add(href);
                return Task.FromResult<ModuleReportInfo?>(Sample(selected: "all", page: href.Contains("page=2") ? 2 : 1, totalRows: 250));
            },
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        await subject.GoToPageAsync(2);

        Assert.Contains("period=all", calls[1]);
        Assert.Contains("page=2", calls[1]);
        Assert.Equal(2, subject.Report!.Page);
    }

    [Fact]
    public async Task Go_to_runs_only_where_the_caller_may_open_the_target()
    {
        Guid? opened = null;
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (_, _) => Task.FromResult<ModuleReportInfo?>(Sample()),
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (id, _) => { opened = id; return Task.CompletedTask; });
        await subject.LoadAsync();
        var row = subject.Report!.Rows[0];

        await subject.GoToAsync(row with { CanOpenTarget = false });
        Assert.Null(opened);

        await subject.GoToAsync(row);
        Assert.Equal(row.TargetDocumentId, opened);
    }

    [Fact]
    public async Task A_failed_load_shows_the_error_state()
    {
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (_, _) => Task.FromResult<ModuleReportInfo?>(null),
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();

        Assert.True(subject.Failed);
        Assert.Null(subject.Report);
    }

    [Fact]
    public async Task A_disabled_download_is_not_requested_and_shows_its_reason()
    {
        const string reason = "DATEV export is not configured for 'Acme': DATEV advisor number.";
        var requested = false;
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (_, _) => Task.FromResult<ModuleReportInfo?>(Sample()),
            _ => { requested = true; return Task.FromResult<ModuleReportDownload?>(null); },
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        var opened = await subject.OpenDownloadAsync(
            new ModuleReportDownloadInfo("datev-extf", "DATEV EXTF", "/api/documents/x/report/download?format=datev-extf")
            {
                DisabledReason = reason,
            });

        Assert.Null(opened);
        Assert.False(requested);
        Assert.Equal(reason, subject.DownloadError);
    }

    [Fact]
    public async Task A_refused_download_shows_the_refusals_sentence_and_leaves_busy()
    {
        const string sentence = "DATEV export is not configured for 'Acme': DATEV advisor number.";
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (_, _) => Task.FromResult<ModuleReportInfo?>(Sample()),
            _ => Task.FromException<ModuleReportDownload?>(new ApiActionException(sentence)),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        var opened = await subject.OpenDownloadAsync("/api/documents/x/report/download?format=datev-extf");

        Assert.Null(opened);
        Assert.Equal(sentence, subject.DownloadError);
        Assert.False(subject.IsBusy);
    }

    [Fact]
    public async Task A_download_without_a_file_or_a_refusal_shows_the_generic_failure()
    {
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (_, _) => Task.FromResult<ModuleReportInfo?>(Sample()),
            _ => Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        var opened = await subject.OpenDownloadAsync("/api/documents/x/report/download?format=csv-iso");

        Assert.Null(opened);
        Assert.Equal(Alcifra.Localization.Strings.Get("ReportDownloadFailed"), subject.DownloadError);
    }

    [Fact]
    public async Task Reloading_the_report_clears_a_previous_download_error()
    {
        var refused = true;
        var subject = new ModuleReportViewModel("/api/documents/x/report",
            (_, _) => Task.FromResult<ModuleReportInfo?>(Sample()),
            _ => refused
                ? Task.FromException<ModuleReportDownload?>(new ApiActionException("DATEV export is not configured."))
                : Task.FromResult<ModuleReportDownload?>(null),
            (_, _) => Task.CompletedTask);

        await subject.LoadAsync();
        await subject.OpenDownloadAsync("/api/documents/x/report/download?format=datev-extf");
        Assert.NotNull(subject.DownloadError);

        refused = false;
        await subject.LoadAsync();

        Assert.Null(subject.DownloadError);
    }
}
