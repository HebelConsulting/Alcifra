namespace Alcifra.Client.Models;

// The JSON shape of a live module report (ABI 2.7, ADR 1175) as DocumentReportController serves it (#2826).
public sealed class ModuleReportResponse
{
    public List<ModuleReportColumnDto>? Columns { get; set; }
    public List<ModuleReportRowDto>? Rows { get; set; }
    public List<ModuleReportRowDto>? SumRows { get; set; }
    public List<ModuleReportSectionDto>? Sections { get; set; }
    public List<ModuleReportFilterDto>? Filters { get; set; }
    public List<ModuleReportDownloadDto>? Downloads { get; set; }
    public int TotalRows { get; set; }
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 100;
    public string? SortKey { get; set; }
    public bool SortDescending { get; set; }
    public string? SearchLabel { get; set; }
    public string? Search { get; set; }
}

public sealed class ModuleReportColumnDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Kind { get; set; } = "text";
    public bool IsRowTarget { get; set; }
    public bool IsSortable { get; set; }
}

public sealed class ModuleReportRowDto
{
    public List<string?> Cells { get; set; } = [];
    public Guid? TargetDocumentId { get; set; }
    public Guid? TargetParentId { get; set; }
    public bool CanOpenTarget { get; set; }
}

public sealed class ModuleReportSectionDto
{
    public string Title { get; set; } = string.Empty;
    public List<ModuleReportRowDto> Rows { get; set; } = [];
}

public sealed class ModuleReportFilterOptionDto
{
    public string Value { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
}

public sealed class ModuleReportFilterDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public List<ModuleReportFilterOptionDto> Options { get; set; } = [];
    public string? SelectedValue { get; set; }
}

public sealed class ModuleReportDownloadDto
{
    public string Key { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string Href { get; set; } = string.Empty;

    /// <summary>Why the download is unavailable in the current filter state, already localized (ABI 2.10, ADR 1200); null when available.</summary>
    public string? DisabledReason { get; set; }
}
