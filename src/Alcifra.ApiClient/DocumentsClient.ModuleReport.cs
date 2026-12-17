using System.Net.Http;
using System.Text.Json;
using Alcifra.Localization;

namespace Alcifra.ApiClient;

/// <summary>One column of a live module report (ABI 2.7, ADR 1175; #2826).</summary>
public sealed record ModuleReportColumnInfo(string Key, string Label, string Kind, bool IsRowTarget)
{
    /// <summary>Whether the clients make the header a sort control (ABI 2.7).</summary>
    public bool IsSortable { get; init; }
}

/// <summary>One row of a live module report.</summary>
public sealed record ModuleReportRowInfo(IReadOnlyList<string?> Cells, Guid? TargetDocumentId, Guid? TargetParentId, bool CanOpenTarget);

/// <summary>An extra section below the report's rows (e.g. the undated invoices).</summary>
public sealed record ModuleReportSectionInfo(string Title, IReadOnlyList<ModuleReportRowInfo> Rows);

/// <summary>One option of a report filter.</summary>
public sealed record ModuleReportFilterOptionInfo(string Value, string Label);

/// <summary>One dropdown a report offers.</summary>
public sealed record ModuleReportFilterInfo(string Key, string Label, IReadOnlyList<ModuleReportFilterOptionInfo> Options, string? SelectedValue);

/// <summary>One download a report offers.</summary>
public sealed record ModuleReportDownloadInfo(string Key, string Label, string Href)
{
    /// <summary>
    /// Why this download cannot be produced in the current filter state, already localized (ABI 2.10, ADR 1200);
    /// null when it is available. The clients disable the button and show the sentence beside it.
    /// </summary>
    public string? DisabledReason { get; init; }

    /// <summary>Whether the download may be offered; false with a reason shows it disabled.</summary>
    public bool IsEnabled => string.IsNullOrWhiteSpace(DisabledReason);
}

/// <summary>The live module report the core serves for a report document.</summary>
public sealed record ModuleReportInfo(
    IReadOnlyList<ModuleReportColumnInfo> Columns,
    IReadOnlyList<ModuleReportRowInfo> Rows,
    IReadOnlyList<ModuleReportRowInfo> SumRows,
    IReadOnlyList<ModuleReportSectionInfo> Sections,
    IReadOnlyList<ModuleReportFilterInfo> Filters,
    IReadOnlyList<ModuleReportDownloadInfo> Downloads)
{
    /// <summary>Main rows matching the filters and search across all pages (ABI 2.7).</summary>
    public int TotalRows { get; init; }

    /// <summary>The 1-based page these rows are from.</summary>
    public int Page { get; init; } = 1;

    /// <summary>The page size the report was served with.</summary>
    public int PageSize { get; init; } = 100;

    /// <summary>The column key the module actually sorted by, or null for its default order.</summary>
    public string? SortKey { get; init; }

    /// <summary>Whether <see cref="SortKey"/> is descending.</summary>
    public bool SortDescending { get; init; }

    /// <summary>The module's localized label for a search box, or null when the report offers no search.</summary>
    public string? SearchLabel { get; init; }

    /// <summary>The search text the report was filtered by, or null.</summary>
    public string? Search { get; init; }
}

/// <summary>A report download's bytes and file name, owning the response until disposed.</summary>
public sealed class ModuleReportDownload : IDisposable
{
    private readonly HttpResponseMessage _response;

    internal ModuleReportDownload(HttpResponseMessage response, Stream content, string fileName)
    {
        _response = response;
        Content = content;
        FileName = fileName;
    }

    public Stream Content { get; }

    public string FileName { get; }

    public void Dispose()
    {
        Content.Dispose();
        _response.Dispose();
    }
}

public sealed partial class DocumentsClient
{
    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// A report document's live table (ABI 2.7, ADR 1175): the <c>report</c> rel's address with the chosen filter values
    /// appended as query parameters (ADR 0557).
    /// </summary>
    public async Task<ModuleReportInfo?> GetModuleReportAsync(
        string href, IReadOnlyDictionary<string, string>? filters = null, CancellationToken cancellationToken = default)
    {
        var url = href;
        if (filters is { Count: > 0 })
        {
            var query = string.Join('&', filters
                .Where(kv => kv.Value.Length > 0)
                .Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            if (query.Length > 0)
            {
                url = $"{href}?{query}";
            }
        }

        using var response = await _core.Http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        var dto = JsonSerializer.Deserialize<ReportDto>(await response.Content.ReadAsStringAsync(cancellationToken), ReportJson);
        if (dto is null)
        {
            return null;
        }

        return new ModuleReportInfo(
            [.. (dto.Columns ?? []).Select(c => new ModuleReportColumnInfo(c.Key ?? string.Empty, c.Label ?? string.Empty, c.Kind ?? "text", c.IsRowTarget)
            {
                IsSortable = c.IsSortable,
            })],
            [.. (dto.Rows ?? []).Select(Row)],
            [.. (dto.SumRows ?? []).Select(Row)],
            [.. (dto.Sections ?? []).Select(s => new ModuleReportSectionInfo(s.Title ?? string.Empty, [.. (s.Rows ?? []).Select(Row)]))],
            [.. (dto.Filters ?? []).Select(f => new ModuleReportFilterInfo(
                f.Key ?? string.Empty, f.Label ?? string.Empty,
                [.. (f.Options ?? []).Select(o => new ModuleReportFilterOptionInfo(o.Value ?? string.Empty, o.Label ?? string.Empty))],
                f.SelectedValue))],
            [.. (dto.Downloads ?? []).Select(d => new ModuleReportDownloadInfo(d.Key ?? string.Empty, d.Label ?? string.Empty, d.Href ?? string.Empty)
            {
                DisabledReason = string.IsNullOrWhiteSpace(d.DisabledReason) ? null : d.DisabledReason,
            })])
        {
            TotalRows = dto.TotalRows ?? dto.Rows?.Count ?? 0,
            Page = dto.Page ?? 1,
            PageSize = dto.PageSize ?? 100,
            SortKey = dto.SortKey,
            SortDescending = dto.SortDescending ?? false,
            SearchLabel = dto.SearchLabel,
            Search = dto.Search,
        };
    }

    /// <summary>Opens one of the report's downloads, streaming the module's file (the caller disposes).</summary>
    /// <exception cref="ApiActionException">The server refused the download; its message is the localized
    /// refusal (the module's own catalog sentence, ADR 0767, or the core catalog's, ADR 1131).</exception>
    public async Task<ModuleReportDownload?> OpenModuleReportDownloadAsync(string href, CancellationToken cancellationToken = default)
    {
        var response = await _core.Http.GetAsync(href, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // A module's refusal arrives as the same RFC 7807 problem a core refusal does, with a detail its own
            // catalog composed for the request culture (ADR 0767) — licensed server text (ApiCore.ProblemAsync).
            // Returning null swallowed the sentence that tells the user what to configure or fix.
            var (code, module, detail) = await ApiCore.ProblemAsync(response, cancellationToken);
            response.Dispose();
            throw new ApiActionException(code is null && string.IsNullOrWhiteSpace(detail)
                ? Strings.Get("ReportDownloadFailed")
                : ApiErrorText.For(code, module, detail));
        }

        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var disposition = response.Content.Headers.ContentDisposition;
        var fileName = disposition?.FileNameStar ?? disposition?.FileName?.Trim('"') ?? "report.csv";
        return new ModuleReportDownload(response, stream, fileName);
    }

    private static ModuleReportRowInfo Row(ReportRowDto row) =>
        new([.. row.Cells ?? []], row.TargetDocumentId, row.TargetParentId, row.CanOpenTarget);

    private sealed class ReportDto
    {
        public List<ColumnDto>? Columns { get; set; }
        public List<ReportRowDto>? Rows { get; set; }
        public List<ReportRowDto>? SumRows { get; set; }
        public List<SectionDto>? Sections { get; set; }
        public List<FilterDto>? Filters { get; set; }
        public List<DownloadDto>? Downloads { get; set; }
        public int? TotalRows { get; set; }
        public int? Page { get; set; }
        public int? PageSize { get; set; }
        public string? SortKey { get; set; }
        public bool? SortDescending { get; set; }
        public string? SearchLabel { get; set; }
        public string? Search { get; set; }
    }

    private sealed class ColumnDto
    {
        public string? Key { get; set; }
        public string? Label { get; set; }
        public string? Kind { get; set; }
        public bool IsRowTarget { get; set; }
        public bool IsSortable { get; set; }
    }

    private sealed class ReportRowDto
    {
        public List<string?>? Cells { get; set; }
        public Guid? TargetDocumentId { get; set; }
        public Guid? TargetParentId { get; set; }
        public bool CanOpenTarget { get; set; }
    }

    private sealed class SectionDto
    {
        public string? Title { get; set; }
        public List<ReportRowDto>? Rows { get; set; }
    }

    private sealed class FilterDto
    {
        public string? Key { get; set; }
        public string? Label { get; set; }
        public List<OptionDto>? Options { get; set; }
        public string? SelectedValue { get; set; }
    }

    private sealed class OptionDto
    {
        public string? Value { get; set; }
        public string? Label { get; set; }
    }

    private sealed class DownloadDto
    {
        public string? Key { get; set; }
        public string? Label { get; set; }
        public string? Href { get; set; }
        public string? DisabledReason { get; set; }
    }
}
