using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient;

// Reading a document's index data, split from the main DocumentsClient file by responsibility (the
// 1000-line rule): the served field groups, and the DocumentReference targets the server resolved for them
// (ADR 0773).
public sealed partial class DocumentsClient
{
    public sealed record IndexField(string FieldName, IReadOnlyList<string> Values, string DataType = "Text")
    {
        /// <summary>Per-value provenance (ADR 1169), index-aligned with <see cref="Values"/>:
        /// <c>"extracted"</c> (a core extractor read it from the document's content) or <c>"edited"</c>
        /// (a person wrote it); null when nothing can say. The panes badge the two known states.</summary>
        public IReadOnlyList<string?> Origins { get; init; } = [];

        /// <summary>The extractor's reading kept beside an edited value (ADR 1183), index-aligned with
        /// <see cref="Values"/>; null for an extracted value, an unknown origin, another field, or a row that
        /// predates the column. Shown in the orange badge's tooltip.</summary>
        public IReadOnlyList<string?> MachineValues { get; init; } = [];

        /// <summary>The field-level badge for an editor's LABEL (ADR 1169): "edited" wins over "extracted",
        /// because the overwrite warning is the one a person must see; null when nothing can say. The rule
        /// lives in <see cref="Alcifra.Presentation.IndexOrigins"/> so both clients answer it identically.</summary>
        public string? OriginSummary => Alcifra.Presentation.IndexOrigins.Summary(Origins);

        /// <summary>A DocumentReference field's resolved targets (ADR 0773), index-aligned with
        /// <see cref="Values"/> — server-resolved, so the pane neither fetches per value nor composes an
        /// address (ADRs 0543/0557). Empty for every other field type.</summary>
        public IReadOnlyList<IndexFieldTarget> Targets { get; init; } = [];
    }

    /// <summary>One resolved target of a DocumentReference value. No name and no links means the server
    /// says it is not available to this caller — which the pane draws as such, never as a bare id.</summary>
    public sealed record IndexFieldTarget(Guid Id, string? Name, IReadOnlyList<IndexFieldLink> Links)
    {
        public bool CanOpen => Links.Any(l => l.Rel == "document");
    }

    /// <summary>One advertised address on a target — its presence is the server saying "available to you,
    /// here, now" (ADR 0543), which is what the pane gates the affordance on.</summary>
    public sealed record IndexFieldLink(string Rel, string Href);

    public async Task<List<IndexField>> GetIndexDataAsync(string indexDataHref, CancellationToken cancellationToken = default)
    {
        var response = await _core.Http.GetFromJsonAsync<JsonElement>(indexDataHref, cancellationToken);
        var fields = new List<IndexField>();
        if (response.TryGetProperty("fields", out var items))
        {
            foreach (var field in items.EnumerateArray())
            {
                var values = field.TryGetProperty("values", out var vs) && vs.ValueKind == JsonValueKind.Array
                    ? vs.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                    : [];
                fields.Add(new IndexField(
                    field.GetProperty("fieldName").GetString() ?? "",
                    values,
                    field.TryGetProperty("dataType", out var dt) ? dt.GetString() ?? "Text" : "Text")
                {
                    Targets = ParseTargets(field),
                    Origins = ParseOrigins(field),
                    MachineValues = ParseMachineValues(field),
                });
            }
        }

        return fields;
    }

    /// <summary>The per-value provenance of a field (ADR 1169), index-aligned with the values; an absent
    /// member is all-null, which the panes show without a badge.</summary>
    private static List<string?> ParseOrigins(JsonElement field)
    {
        if (!field.TryGetProperty("origins", out var origins) || origins.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. origins.EnumerateArray().Select(o => o.ValueKind == JsonValueKind.String ? o.GetString() : null)];
    }

    /// <summary>The extractor's reading beside an edited value (ADR 1183), index-aligned with the values; an
    /// absent member is all-null, which shows the plain orange tooltip.</summary>
    private static List<string?> ParseMachineValues(JsonElement field)
    {
        if (!field.TryGetProperty("machineValues", out var values) || values.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return [.. values.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : null)];
    }

    /// <summary>The resolved targets of a DocumentReference field (ADR 0773), in wire order so they stay
    /// index-aligned with the values.</summary>
    private static List<IndexFieldTarget> ParseTargets(JsonElement field)
    {
        if (!field.TryGetProperty("targets", out var targets) || targets.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return targets.EnumerateArray().Select(t => new IndexFieldTarget(
            t.TryGetProperty("id", out var id) ? id.GetGuid() : Guid.Empty,
            t.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null,
            t.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Array
                ? links.EnumerateArray().Select(l => new IndexFieldLink(
                    l.TryGetProperty("rel", out var rel) ? rel.GetString() ?? "" : "",
                    l.TryGetProperty("href", out var href) ? href.GetString() ?? "" : "")).ToList()
                : [])).ToList();
    }
}
