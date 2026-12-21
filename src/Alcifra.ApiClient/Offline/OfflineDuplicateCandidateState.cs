using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// What the duplicate-merge helper needs to know about an existing candidate document (ADR 1230 slice 5): its
/// mask identity and field mapping, current version, current index values and tags, read by following the rels
/// the candidate's advertised <c>self</c> resource offers (ADR 0543).
/// </summary>
public sealed record OfflineDuplicateCandidateState(
    Guid DocumentId,
    string Name,
    string Href,
    Guid MaskId,
    Guid MaskVersionId,
    Guid? CurrentVersionId,
    string? CurrentVersionSha256,
    IReadOnlyDictionary<Guid, IReadOnlyList<string>> FieldValuesByDefinition,
    IReadOnlyDictionary<string, IReadOnlyList<string>> FieldValuesByName,
    IReadOnlyDictionary<string, Guid> FieldDefinitionIdsByName,
    IReadOnlySet<string> Tags)
{
    /// <summary>Reads the candidate's current state from the server over its advertised resource and rels.</summary>
    public static async Task<OfflineDuplicateCandidateState> LoadAsync(
        ApiCore core, string documentHref, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(core);
        if (string.IsNullOrWhiteSpace(documentHref))
        {
            throw new OfflineSyncResolutionException("Loading a duplicate candidate needs its advertised document href.");
        }

        using var document = await core.Http.GetAsync(documentHref, cancellationToken);
        if (!document.IsSuccessStatusCode)
        {
            throw new OfflineSyncResolutionException(
                $"Reading the duplicate candidate failed ({(int)document.StatusCode}).");
        }

        var json = await document.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var links = ApiCore.ParseLinks(json)
            ?? throw new OfflineSyncResolutionException("The duplicate candidate advertised no links.");
        var id = GuidOf(json, "id");
        if (id == Guid.Empty)
        {
            throw new OfflineSyncResolutionException("The duplicate candidate resource carries no document id.");
        }

        var name = Str(json, "name") ?? string.Empty;
        var maskHref = links.Href("mask")
            ?? throw new OfflineSyncResolutionException("The duplicate candidate advertised no 'mask' rel.");
        var maskJson = await core.Http.GetFromJsonAsync<JsonElement>(maskHref, cancellationToken);
        var maskId = GuidOf(maskJson, "maskId");
        var maskVersionId = GuidOf(maskJson, "maskVersionId");
        if (maskId == Guid.Empty || maskVersionId == Guid.Empty)
        {
            throw new OfflineSyncResolutionException("The duplicate candidate carries no mask assignment.");
        }

        var fieldIdsByName = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        if (ApiCore.ParseLinks(maskJson)?.Href("definition") is { } definitionHref)
        {
            var definition = await core.Http.GetFromJsonAsync<JsonElement>(definitionHref, cancellationToken);
            if (definition.TryGetProperty("fields", out var fieldRows) && fieldRows.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fieldRows.EnumerateArray())
                {
                    var fieldId = GuidOf(field, "id");
                    var fieldName = Str(field, "name");
                    if (fieldId != Guid.Empty && !string.IsNullOrEmpty(fieldName))
                    {
                        fieldIdsByName[fieldName] = fieldId;
                    }
                }
            }
        }

        var valuesByDefinition = new Dictionary<Guid, IReadOnlyList<string>>();
        var valuesByName = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        if (links.Href("index-data") is { } indexDataHref)
        {
            var indexData = await core.Http.GetFromJsonAsync<JsonElement>(indexDataHref, cancellationToken);
            if (indexData.TryGetProperty("fields", out var fieldRows) && fieldRows.ValueKind == JsonValueKind.Array)
            {
                foreach (var field in fieldRows.EnumerateArray())
                {
                    var fieldName = Str(field, "fieldName");
                    var fieldId = GuidOf(field, "fieldDefinitionId");
                    var values = ReadValues(field);
                    if (fieldId != Guid.Empty)
                    {
                        valuesByDefinition[fieldId] = values;
                    }

                    if (!string.IsNullOrEmpty(fieldName))
                    {
                        valuesByName[fieldName] = values;
                        if (fieldId != Guid.Empty)
                        {
                            fieldIdsByName[fieldName] = fieldId;
                        }
                    }
                }
            }
        }

        Guid? currentVersionId = null;
        string? currentSha = null;
        if (links.Href("versions") is { } versionsHref)
        {
            var versions = await core.Http.GetFromJsonAsync<JsonElement>(versionsHref, cancellationToken);
            if (VersionsClient.PickCurrentVersionElement(versions) is { } current)
            {
                currentVersionId = GuidOf(current.Version, "id");
                currentSha = Str(current.Version, "sha256Hash");
            }
        }

        var tags = new HashSet<string>(StringComparer.Ordinal);
        if (links.Href("tags") is { } tagsHref)
        {
            var tagJson = await core.Http.GetFromJsonAsync<JsonElement>(tagsHref, cancellationToken);
            if (tagJson.TryGetProperty("tags", out var tagRows) && tagRows.ValueKind == JsonValueKind.Array)
            {
                foreach (var tag in tagRows.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.String
                        && OfflineSyncFingerprint.NormalizeTag(tag.GetString()) is { Length: > 0 } normalized)
                    {
                        tags.Add(normalized);
                    }
                }
            }
        }

        return new OfflineDuplicateCandidateState(
            id, name, documentHref, maskId, maskVersionId, currentVersionId, currentSha,
            valuesByDefinition, valuesByName, fieldIdsByName, tags);
    }

    private static IReadOnlyList<string> ReadValues(JsonElement field) =>
        field.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Array
            ? [.. values.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty)]
            : [];

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static Guid GuidOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && Guid.TryParse(value.GetString(), out var id)
            ? id
            : Guid.Empty;
}
