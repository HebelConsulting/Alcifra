using System.Globalization;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Api.Hypermedia;
using Alcifra.Infrastructure.Persistence;
using Alcifra.ModuleAbi;

namespace Alcifra.Api.Controllers;

/// <summary>
/// A live report document's table and its downloads (ABI 2.7, ADR 1175; #2826): the core renders the resource and
/// streams the module's files; the module supplies columns, rows, filters, sums and download formats.
/// </summary>
/// <remarks>
/// The caller must be able to SEE the report document (its folder's rights gate the view); each row's Go-to target is
/// separately gated by the caller's right on that INVOICE — <c>canOpenTarget</c> says whether the button works. Rows are
/// never filtered by invoice rights: the report is the accounting view of the LegalEntity folder's readers.
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}/report")]
[Authorize]
public class DocumentReportController(
    AlcifraDbContext dbContext, DocumentAccessService access, ModuleReportEvaluator reports) : ControllerBase
{
    public class ReportColumnResource
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Kind { get; set; } = "text";
        public bool IsRowTarget { get; set; }
        public bool IsSortable { get; set; }
    }

    public class ReportRowResource
    {
        public List<string?> Cells { get; set; } = [];
        public Guid? TargetDocumentId { get; set; }
        public Guid? TargetParentId { get; set; }
        public bool CanOpenTarget { get; set; }
    }

    public class ReportSectionResource
    {
        public string Title { get; set; } = string.Empty;
        public List<ReportRowResource> Rows { get; set; } = [];
    }

    public class ReportFilterOptionResource
    {
        public string Value { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
    }

    public class ReportFilterResource
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public List<ReportFilterOptionResource> Options { get; set; } = [];
        public string? SelectedValue { get; set; }
    }

    public class ReportDownloadResource
    {
        public string Key { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string Href { get; set; } = string.Empty;

        /// <summary>Why the download is unavailable in the current filter state, already localized (ABI 2.10, ADR 1200); null when available.</summary>
        public string? DisabledReason { get; set; }
    }

    public class ReportResource : HypermediaResource
    {
        public List<ReportColumnResource> Columns { get; set; } = [];
        public List<ReportRowResource> Rows { get; set; } = [];
        public List<ReportRowResource> SumRows { get; set; } = [];
        public List<ReportSectionResource> Sections { get; set; } = [];
        public List<ReportFilterResource> Filters { get; set; } = [];
        public List<ReportDownloadResource> Downloads { get; set; } = [];
        public int TotalRows { get; set; }
        public int Page { get; set; }
        public int PageSize { get; set; }
        public string? SortKey { get; set; }
        public bool SortDescending { get; set; }
        public string? SearchLabel { get; set; }
        public string? Search { get; set; }
    }

    // Query parameters the core reserves for itself (ABI 2.7): they never reach the module's Filters dictionary.
    private static readonly HashSet<string> ReservedQueryKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "format", "page", "pageSize", "sort", "order", "q",
    };

    [HttpGet]
    public async Task<IActionResult> Get(Guid documentId, CancellationToken cancellationToken)
    {
        if (await ResolveAsync(documentId, cancellationToken) is not { } resolved)
        {
            return NotFound();
        }

        if (!resolved.Allowed)
        {
            return Forbid();
        }

        var page = ParsePage(Request.Query["page"].ToString());
        var pageSize = ParsePageSize(Request.Query["pageSize"].ToString());
        var sortKey = QueryValue("sort");
        var sortDescending = string.Equals(QueryValue("order"), "desc", StringComparison.OrdinalIgnoreCase);
        var search = QueryValue("q");
        var filters = QueryFilters();
        var report = await reports.GetAsync(
            documentId, resolved.MaskId, filters, CultureInfo.CurrentUICulture, DateTimeOffset.UtcNow, cancellationToken,
            new ModuleReportQuery(page, pageSize, sortKey, sortDescending, search));
        if (report is null)
        {
            return NotFound();
        }

        var targets = report.Rows.Concat(report.ExtraSections?.SelectMany(s => s.Rows) ?? [])
            .SelectMany(r => r.TargetDocumentId is { } id ? [id] : Array.Empty<Guid>())
            .Distinct()
            .ToList();
        // A row may name a document that no longer exists (deleted since the module's read): it is simply not
        // openable, and the rights service would throw resolving a governing scope for it.
        var existingTargets = targets.Count == 0
            ? []
            : await dbContext.Documents.AsNoTracking()
                .Where(d => targets.Contains(d.Id))
                .Select(d => new { d.Id, d.ParentId })
                .ToListAsync(cancellationToken);
        var rights = existingTargets.Count == 0
            ? new Dictionary<Guid, Alcifra.Application.Abstractions.EffectiveRights>()
            : await access.GetCallerRightsForManyAsync([.. existingTargets.Select(t => t.Id)], cancellationToken);
        var parents = existingTargets.ToDictionary(t => t.Id, t => t.ParentId);

        ReportRowResource Row(ModuleReportRow row) => new()
        {
            Cells = [.. row.Cells],
            TargetDocumentId = row.TargetDocumentId,
            TargetParentId = row.TargetDocumentId is { } tid ? parents.GetValueOrDefault(tid) : null,
            CanOpenTarget = row.TargetDocumentId is { } id && rights.TryGetValue(id, out var r) && r.CanSee,
        };

        return Ok(new ReportResource
        {
            Columns = [.. report.Columns.Select(c => new ReportColumnResource
            {
                Key = c.Key,
                Label = c.Label,
                Kind = c.Kind.ToString().ToLowerInvariant(),
                IsRowTarget = c.IsRowTarget,
                IsSortable = c.IsSortable,
            })],
            Rows = [.. report.Rows.Select(Row)],
            SumRows = [.. report.SumRows.Select(Row)],
            Sections = [.. (report.ExtraSections ?? []).Select(s => new ReportSectionResource
            {
                Title = s.Title,
                Rows = [.. s.Rows.Select(Row)],
            })],
            Filters = [.. report.Filters.Select(f => new ReportFilterResource
            {
                Key = f.Key,
                Label = f.Label,
                Options = [.. f.Options.Select(o => new ReportFilterOptionResource { Value = o.Value, Label = o.Label })],
                SelectedValue = f.SelectedValue,
            })],
            Downloads = [.. report.Downloads.Select(d => new ReportDownloadResource
            {
                Key = d.Key,
                Label = d.Label,
                Href = DownloadHref(documentId, d.Key, report.Filters, filters, report.SortKey, report.SortDescending, search),
                DisabledReason = string.IsNullOrWhiteSpace(d.DisabledReason) ? null : d.DisabledReason,
            })],
            TotalRows = report.TotalRows ?? report.Rows.Count,
            Page = page,
            PageSize = pageSize,
            SortKey = report.SortKey,
            SortDescending = report.SortDescending,
            SearchLabel = report.SearchLabel,
            Search = search,
            Links =
            [
                new Link("self", $"/api/documents/{documentId}/report{Request.QueryString.Value}", "GET"),
                new Link("document", $"/api/documents/{documentId}", "GET"),
            ],
        });
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public IActionResult Head() => NoContent();

    /// <summary>One of the report's declared downloads, streamed from the module.</summary>
    [HttpGet("download")]
    public async Task<IActionResult> Download(Guid documentId, CancellationToken cancellationToken)
    {
        if (await ResolveAsync(documentId, cancellationToken) is not { } resolved)
        {
            return NotFound();
        }

        if (!resolved.Allowed)
        {
            return Forbid();
        }

        var format = Request.Query["format"].ToString();
        if (string.IsNullOrWhiteSpace(format))
        {
            return BadRequest(new { errorCode = "REPORT_FORMAT_REQUIRED", detail = "A report download needs ?format=<key>." });
        }

        var query = new ModuleReportQuery(
            1, ModuleReportPaging.DefaultPageSize, QueryValue("sort"),
            string.Equals(QueryValue("order"), "desc", StringComparison.OrdinalIgnoreCase), QueryValue("q"));
        var file = await reports.DownloadAsync(
            documentId, resolved.MaskId, format, QueryFilters(), CultureInfo.CurrentUICulture, DateTimeOffset.UtcNow, cancellationToken, query);
        return file is null ? NotFound() : File(file.Content, file.ContentType, file.FileName);
    }

    [HttpHead("download")]
    public IActionResult DownloadHead() => NoContent();

    // The document and its mask, plus whether the CALLER may see the report document. Null record when no such document.
    private async Task<(Guid MaskId, bool Allowed)?> ResolveAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var document = await dbContext.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.Id, d.MaskVersionId })
            .FirstOrDefaultAsync(cancellationToken);
        if (document?.MaskVersionId is not { } maskVersionId)
        {
            return null;
        }

        var maskId = await dbContext.MaskVersions.AsNoTracking()
            .Where(v => v.Id == maskVersionId)
            .Select(v => (Guid?)v.MaskId)
            .FirstOrDefaultAsync(cancellationToken);
        if (maskId is not { } mask)
        {
            return null;
        }

        return (mask, await access.CanSeeAsync(documentId, cancellationToken));
    }

    private Dictionary<string, string> QueryFilters() =>
        Request.Query
            .Where(q => !ReservedQueryKeys.Contains(q.Key) && q.Value.Count > 0 && q.Value[0] is { Length: > 0 })
            .ToDictionary(q => q.Key, q => q.Value[0]!, StringComparer.OrdinalIgnoreCase);

    private string? QueryValue(string key) =>
        Request.Query.TryGetValue(key, out var values) && values.Count > 0 && values[0]?.Trim() is { Length: > 0 } value
            ? value
            : null;

    private static int ParsePage(string raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var page) ? Math.Max(1, page) : 1;

    private static int ParsePageSize(string raw) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size)
            ? Math.Clamp(size, 1, ModuleReportPaging.MaxPageSize)
            : ModuleReportPaging.DefaultPageSize;

    private static string DownloadHref(
        Guid documentId, string format, IReadOnlyList<ModuleReportFilter> filters, IReadOnlyDictionary<string, string> requested,
        string? sortKey, bool sortDescending, string? search)
    {
        var parts = new List<string> { $"format={Uri.EscapeDataString(format)}" };
        foreach (var filter in filters)
        {
            var value = filter.SelectedValue ?? requested.GetValueOrDefault(filter.Key);
            if (!string.IsNullOrEmpty(value))
            {
                parts.Add($"{Uri.EscapeDataString(filter.Key)}={Uri.EscapeDataString(value)}");
            }
        }

        if (!string.IsNullOrEmpty(search))
        {
            parts.Add($"q={Uri.EscapeDataString(search)}");
        }

        if (!string.IsNullOrEmpty(sortKey))
        {
            parts.Add($"sort={Uri.EscapeDataString(sortKey)}");
            parts.Add($"order={(sortDescending ? "desc" : "asc")}");
        }

        return $"/api/documents/{documentId}/report/download?{string.Join('&', parts)}";
    }
}
