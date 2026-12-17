using System.Globalization;

namespace Alcifra.ModuleAbi;

/// <summary>What a report column carries — the client's alignment and formatting hint; cells are display text.</summary>
public enum ModuleReportColumnKind
{
    /// <summary>Free text — left-aligned.</summary>
    Text = 0,

    /// <summary>A date shown as display text — left-aligned.</summary>
    Date = 1,

    /// <summary>A decimal amount shown as display text — right-aligned.</summary>
    Decimal = 2,

    /// <summary>A whole number shown as display text — right-aligned.</summary>
    Integer = 3,
}

/// <summary>One column of a module's live report table (ABI 2.7): its stable key, its already-localized label and its kind.</summary>
/// <param name="Key">Stable column key — the module uses it in its own exports; cells are positional beside the columns.</param>
/// <param name="Label">What the column header says, already localized by the module in the request's culture.</param>
/// <param name="Kind">Alignment/format hint for the client: dates and numbers are right-aligned, decimal/integer columns formatted as numbers.</param>
public sealed record ModuleReportColumn(string Key, string Label, ModuleReportColumnKind Kind = ModuleReportColumnKind.Text)
{
    /// <summary>
    /// Whether this column's cell is the row's <b>Go-to</b> target (the document name): the clients draw that cell as the
    /// action that opens <see cref="ModuleReportRow.TargetDocumentId"/>, disabled with a reason where the caller may not
    /// read it. Init-only, so a 2.7-column built without it is unaffected.
    /// </summary>
    public bool IsRowTarget { get; init; }

    /// <summary>
    /// Whether the clients make this column's header a sort control (ABI 2.7): clicking it reloads the report with
    /// <c>sort=&lt;Key&gt;</c> and <c>order=asc|desc</c>, and the module sorts before paging. Init-only, so a column
    /// built without it stays unsortable.
    /// </summary>
    public bool IsSortable { get; init; }
}

/// <summary>One row of a module report table (ABI 2.7): cells aligned with <see cref="ModuleReport.Columns"/>, and the document a
/// row's Go-to opens.</summary>
/// <param name="Cells">Display text per column, positional beside the report's columns (null or empty for a blank cell).</param>
/// <param name="TargetDocumentId">The document the row's Go-to action opens, or null when the row has no target. The core
/// answers whether the CALLER may open it; a row the caller may not read keeps its Go-to disabled with a reason.</param>
public sealed record ModuleReportRow(IReadOnlyList<string?> Cells, Guid? TargetDocumentId = null);

/// <summary>One option of a report filter select (ABI 2.7).</summary>
/// <param name="Value">The value sent back as the filter's query parameter.</param>
/// <param name="Label">What the dropdown shows, already localized by the module.</param>
public sealed record ModuleReportFilterOption(string Value, string Label);

/// <summary>A dropdown the report offers (ABI 2.7): year, period — whatever the module's configuration enables.</summary>
/// <param name="Key">The query-parameter name the client sends the chosen value as (appending to the report's href).</param>
/// <param name="Label">The control's label, already localized.</param>
/// <param name="Options">The choices, in display order.</param>
/// <param name="SelectedValue">Which option is currently selected, or null when none matches.</param>
public sealed record ModuleReportFilter(string Key, string Label, IReadOnlyList<ModuleReportFilterOption> Options, string? SelectedValue = null);

/// <summary>An extra section below the report's main rows (ABI 2.7) — e.g. the undated invoices of a tax report, excluded from
/// sums and exports by the module's own contract.</summary>
/// <param name="Title">The section heading, already localized.</param>
/// <param name="Rows">The section's rows.</param>
public sealed record ModuleReportSection(string Title, IReadOnlyList<ModuleReportRow> Rows);

/// <summary>One download the report offers (ABI 2.7): the module's format key and the button's label.</summary>
/// <param name="Key">The format key: the client asks the download endpoint for it (the module's <c>DocumentReportDownload</c>).</param>
/// <param name="Label">What the button says, already localized by the module.</param>
public sealed record ModuleReportDownload(string Key, string Label)
{
    /// <summary>
    /// Why this download cannot be produced in the report's current filter state, already localized in the request's
    /// culture — or null when it is available (ABI 2.10, core ADR 1200). The clients disable the button and show this
    /// sentence beside it; the download endpoint still refuses safely with the module's own 422 if called anyway.
    /// Init-only, so a 2.7 download built without it is unaffected.
    /// </summary>
    public string? DisabledReason { get; init; }
}

/// <summary>
/// The live report a module answers for a document wearing a REPORTS mask (ABI 2.7) — the core renders the table in both
/// clients and never knows what a report is.
/// </summary>
/// <param name="Columns">The columns, in display order.</param>
/// <param name="Rows">The table's main rows, in display order.</param>
/// <param name="Filters">The dropdowns shown above the table, in display order; the client reloads by appending the chosen
/// values as query parameters to the report's own address (ADR 0557).</param>
/// <param name="SumRows">Total rows shown under the header AND at the bottom of the table (never in an export) — e.g. one
/// per currency with its count. Empty when the report shows no sums.</param>
/// <param name="Downloads">The downloads the preview offers, in display order.</param>
/// <param name="ExtraSections">Optional sections below the main rows (e.g. "Without date").</param>
public sealed record ModuleReport(
    IReadOnlyList<ModuleReportColumn> Columns,
    IReadOnlyList<ModuleReportRow> Rows,
    IReadOnlyList<ModuleReportFilter> Filters,
    IReadOnlyList<ModuleReportRow> SumRows,
    IReadOnlyList<ModuleReportDownload> Downloads,
    IReadOnlyList<ModuleReportSection>? ExtraSections = null)
{
    /// <summary>
    /// The number of main rows matching the filters and search across ALL pages (ABI 2.7). The core echoes it so the
    /// clients can show a pager; sums and download cover that whole filtered set. Null — the default — means the module
    /// does not page (the clients show no pager). Init-only.
    /// </summary>
    public int? TotalRows { get; init; }

    /// <summary>
    /// The column <see cref="ModuleReportColumn.Key"/> the module ACTUALLY sorted by (ABI 2.7), or null when it applied
    /// no sort. Answered rather than assumed, because a module may fall back to its default when the requested key is
    /// not sortable. Init-only.
    /// </summary>
    public string? SortKey { get; init; }

    /// <summary>True when <see cref="SortKey"/> was sorted descending (ABI 2.7). Init-only.</summary>
    public bool SortDescending { get; init; }

    /// <summary>
    /// When set, the report offers a free-text search box labelled with this already-localized text (ABI 2.7); the
    /// clients send the trimmed text as the <c>q</c> query parameter and the module filters before counting, sorting and
    /// paging. Null means no search box. Init-only.
    /// </summary>
    public string? SearchLabel { get; init; }
}

/// <summary>The limits the core applies to a report's paging parameters (ABI 2.7): the defaults and the ceiling, so a
/// module can rely on the page numbers and sizes <see cref="ModuleReportContext"/> carries.</summary>
public static class ModuleReportPaging
{
    /// <summary>Items per page when the caller names no <c>pageSize</c>.</summary>
    public const int DefaultPageSize = 100;

    /// <summary>The largest <c>pageSize</c> the core passes to a module; a larger request is clamped to it.</summary>
    public const int MaxPageSize = 200;
}

/// <summary>What a module is told when asked to answer a report (ABI 2.7).</summary>
/// <param name="DocumentId">The report document (wearing one of the module's <c>ReportMasks</c>).</param>
/// <param name="MaskId">The report mask it wears — so one provider can tell combined, own and foreign apart.</param>
/// <param name="TenantId">The tenant. Passed explicitly, like every other module hook.</param>
/// <param name="Filters">The filter values the caller chose, by <see cref="ModuleReportFilter.Key"/>; empty on the first load.
/// The module applies its own defaults for anything missing and says which option it selected.</param>
/// <param name="Culture">The request's UI culture — the module localizes labels and display text for it.</param>
/// <param name="Archive">The module's consent-gated read surface.</param>
/// <param name="Services">The request's service provider (the module's own registrations: its read model, its facade).</param>
public sealed record ModuleReportContext(
    Guid DocumentId,
    Guid MaskId,
    Guid TenantId,
    IReadOnlyDictionary<string, string> Filters,
    CultureInfo Culture,
    IModuleArchiveFacade Archive,
    IServiceProvider Services)
{
    /// <summary>The 1-based page requested (ABI 2.7); 1 on the first load and never below 1.</summary>
    public int Page { get; init; } = 1;

    /// <summary>The page size requested (ABI 2.7), clamped to [1, <see cref="ModuleReportPaging.MaxPageSize"/>];
    /// <see cref="ModuleReportPaging.DefaultPageSize"/> when absent. The module returns at most this many main rows.</summary>
    public int PageSize { get; init; } = ModuleReportPaging.DefaultPageSize;

    /// <summary>The column key the caller asked to sort by (ABI 2.7), or null for the module's default order. The module
    /// sorts before counting, summing and paging, ignores a key it cannot sort, and reports what it applied in
    /// <see cref="ModuleReport.SortKey"/>.</summary>
    public string? SortKey { get; init; }

    /// <summary>True when <see cref="SortKey"/> was asked descending (ABI 2.7).</summary>
    public bool SortDescending { get; init; }

    /// <summary>The trimmed free-text search (<c>q</c>) the caller entered (ABI 2.7), or null when empty. A module that
    /// set <see cref="ModuleReport.SearchLabel"/> filters its rows by it before counting, summing, sorting and paging.</summary>
    public string? Search { get; init; }
}

/// <summary>What a module is told when a report download is requested (ABI 2.7).</summary>
/// <param name="DocumentId">The report document.</param>
/// <param name="MaskId">The report mask it wears.</param>
/// <param name="TenantId">The tenant.</param>
/// <param name="Format">The <see cref="ModuleReportDownload.Key"/> the client clicked.</param>
/// <param name="Filters">The filter values currently selected, as for <see cref="ModuleReportContext.Filters"/>.</param>
/// <param name="Culture">The request's UI culture.</param>
/// <param name="Archive">The module's consent-gated read surface.</param>
/// <param name="Services">The request's service provider.</param>
public sealed record ModuleReportDownloadContext(
    Guid DocumentId,
    Guid MaskId,
    Guid TenantId,
    string Format,
    IReadOnlyDictionary<string, string> Filters,
    CultureInfo Culture,
    IModuleArchiveFacade Archive,
    IServiceProvider Services)
{
    /// <summary>The search currently applied in the preview (ABI 2.7), or null; a download covers the whole filtered
    /// set, never one page.</summary>
    public string? Search { get; init; }

    /// <summary>The order currently applied in the preview (ABI 2.7), if any.</summary>
    public string? SortKey { get; init; }

    /// <summary>True when <see cref="SortKey"/> is descending (ABI 2.7).</summary>
    public bool SortDescending { get; init; }
}

/// <summary>A file a module's report download produces (ABI 2.7): its name, its content type and its bytes as a STREAM the
/// core sends on without buffering it.</summary>
public sealed record ModuleReportFile(string FileName, string ContentType, Stream Content);
