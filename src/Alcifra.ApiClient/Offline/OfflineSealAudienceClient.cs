using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace Alcifra.ApiClient.Offline;

/// <summary>One member of a seal audience with the certificate PEMs content is sealed to (ADR 1230 slice 7).</summary>
public sealed record OfflineSealRecipient(
    Guid UserId, string DisplayName, bool IsManager, IReadOnlyList<string> CertificatePems);

/// <summary>
/// The recipient certificates for wrapping a new or merged sealed-content version offline (ADR 1230 slice 7),
/// answered by the server's <c>offlineSealAudience</c> rel: for an existing sealed document, or for a proposed new
/// sealed document under a parent folder. Public certificates only — never content or keys.
/// </summary>
public sealed record OfflineSealAudienceInfo(
    Guid? DocumentId, string Kind, bool IsPersonal, IReadOnlyList<OfflineSealRecipient> Recipients, string SelfHref)
{
    /// <summary>Every recipient certificate, each once, as the X.509 objects a sealer uses.</summary>
    public IReadOnlyList<X509Certificate2> Certificates() =>
        [.. Recipients.SelectMany(r => r.CertificatePems).Distinct(StringComparer.Ordinal)
            .Select(pem => X509Certificate2.CreateFromPem(pem))];

    /// <summary>Wraps <paramref name="content"/> in the bare CMS envelope sealed to every recipient certificate.</summary>
    public byte[] Seal(byte[] content, string contentType, string? fileName = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var certificates = Certificates();
        try
        {
            return SealedDocument.Seal(content, contentType, certificates, fileName);
        }
        finally
        {
            foreach (var certificate in certificates)
            {
                certificate.Dispose();
            }
        }
    }
}

/// <summary>
/// Reads the seal audience an offline client seals sealed-mask content to (ADR 1230 slice 7), following the root rel
/// and appending the target as a query (ADR 0557): an existing document by id, or a proposed new sealed document by
/// parent folder and sealed mask. Never composes a path (ADR 0543).
/// </summary>
public sealed class OfflineSealAudienceClient(ApiCore core)
{
    public Task<OfflineSealAudienceInfo> GetForDocumentAsync(Guid documentId, CancellationToken cancellationToken = default) =>
        GetAsync($"documentId={Uri.EscapeDataString(documentId.ToString())}", cancellationToken);

    public Task<OfflineSealAudienceInfo> GetForNewDocumentAsync(
        Guid parentId, Guid maskId, CancellationToken cancellationToken = default) =>
        GetAsync(
            $"parentId={Uri.EscapeDataString(parentId.ToString())}&maskId={Uri.EscapeDataString(maskId.ToString())}",
            cancellationToken);

    private async Task<OfflineSealAudienceInfo> GetAsync(string query, CancellationToken cancellationToken)
    {
        var href = await core.RootHrefAsync("offlineSealAudience", cancellationToken);
        using var response = await core.Http.GetAsync($"{href}{(href.Contains('?') ? '&' : '?')}{query}", cancellationToken);
        await ApiCore.ThrowIfProblemAsync(response, "The seal audience could not be read.", cancellationToken);
        var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var recipients = new List<OfflineSealRecipient>();
        if (json.TryGetProperty("recipients", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                var pems = new List<string>();
                if (row.TryGetProperty("certificatePems", out var pemsJson) && pemsJson.ValueKind == JsonValueKind.Array)
                {
                    pems.AddRange(pemsJson.EnumerateArray()
                        .Where(p => p.ValueKind == JsonValueKind.String)
                        .Select(p => p.GetString() ?? string.Empty));
                }

                recipients.Add(new OfflineSealRecipient(
                    row.TryGetProperty("userId", out var userId) && userId.ValueKind == JsonValueKind.String
                    && Guid.TryParse(userId.GetString(), out var id) ? id : Guid.Empty,
                    row.TryGetProperty("displayName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty,
                    row.TryGetProperty("isManager", out var manager) && manager.ValueKind == JsonValueKind.True,
                    pems));
            }
        }

        Guid? documentId = json.TryGetProperty("documentId", out var doc) && doc.ValueKind == JsonValueKind.String
            && Guid.TryParse(doc.GetString(), out var documentGuid)
                ? documentGuid
                : null;
        return new OfflineSealAudienceInfo(
            documentId,
            json.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() ?? string.Empty : string.Empty,
            json.TryGetProperty("isPersonal", out var personal) && personal.ValueKind == JsonValueKind.True,
            recipients,
            ApiCore.ParseLinks(json)?.Href("self")
                ?? throw new OfflineSyncClientException("The seal audience advertised no 'self' rel."));
    }
}
