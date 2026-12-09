using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Alcifra.Cli.Infrastructure;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Has the certificate authority sign a token's CSR as a reader certificate (ADR 1037): the CSR, the holder's
/// address and the attestation go to the authority's admin API, the certificate comes back, and the enrolment door
/// then judges the attestation as for any certificate (ADR 0963). The authority is not the archive: a plain client
/// with the admin secret, which is typed by the administrator and never written anywhere.
/// </summary>
public static class CaSigning
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsCertificateRequest(string text) => text.Contains("BEGIN CERTIFICATE REQUEST", StringComparison.Ordinal);

    public static async Task<(string CertificatePem, string Serial)> SignAsync(
        HttpClient http, Uri authority, Guid tenantId, string csrPem, string holderEmail, AttestationFiles? attestation, CancellationToken cancellationToken)
    {
        // The authority's path, composed from its parts: the "tenants" word alone is not an object-key prefix.
        var path = string.Join('/', "tenants", tenantId.ToString("D"), "sign");
        using var answer = await http.PostAsJsonAsync(new Uri(authority, path),
            new { csrPem, holderEmail, attestation }, Json, cancellationToken);
        if (!answer.IsSuccessStatusCode)
        {
            string? code = null;
            try
            {
                code = (await answer.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken)).GetProperty("errorCode").GetString();
            }
            catch (Exception exception) when (exception is JsonException or KeyNotFoundException)
            {
                // Not a problem document: the status alone names it.
            }

            throw new CliException($"The certificate authority refused to sign: {(int)answer.StatusCode}{(code is null ? string.Empty : $" {code}")}.");
        }

        var issued = await answer.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
        return (issued.GetProperty("certificatePem").GetString()!, issued.GetProperty("serial").GetString() ?? string.Empty);
    }

    /// <summary>The CA's kind name for a composite ML-KEM-768 + P-256 reader (CA ADR 0007) — its wire value.</summary>
    public const string CompositeReaderKind = "reader-mlkem768-p256";

    private const int MlKem768CiphertextLength = 1088;
    private const int P256PointLength = 65;

    /// <summary>
    /// Issues a composite reader certificate for a client-generated key (#2710, slice 4): the CA's possession challenge
    /// against the key's raw SubjectPublicKeyInfo, answered with BOTH halves — the decapsulated secret and the P-256
    /// agreement — exactly as the KEM holder answers its own challenge (CA ADR 0006/0007).
    /// </summary>
    public static async Task<(string CertificatePem, string Serial)> IssueKemAsync(
        HttpClient http, Uri authority, Guid tenantId, string holderEmail, Alcifra.ApiClient.SoftwareCompositeKey key,
        CancellationToken cancellationToken)
    {
        var challenges = string.Join('/', "tenants", tenantId.ToString("D"), "kem-challenges");
        using var created = await http.PostAsJsonAsync(new Uri(authority, challenges),
            new { kind = CompositeReaderKind, holderEmail, spkiDerBase64 = Convert.ToBase64String(key.SpkiDer) }, Json, cancellationToken);
        var challenge = await ReadAsync(created, "open a possession challenge", cancellationToken);

        var wire = Convert.FromBase64String(challenge.GetProperty("ciphertextBase64").GetString()!);
        if (wire.Length != MlKem768CiphertextLength + P256PointLength)
        {
            throw new CliException($"The authority's challenge carries {wire.Length} octets; a P-256 composite challenge carries {MlKem768CiphertextLength + P256PointLength}.");
        }

        var kemSecret = key.Decapsulate(wire[..MlKem768CiphertextLength]);
        var agreementSecret = key.AgreeP256(wire[MlKem768CiphertextLength..]);
        var id = challenge.GetProperty("id").GetGuid();
        using var answered = await http.PostAsJsonAsync(new Uri(authority, $"{challenges}/{id:D}/answer"),
            new { kemSecretBase64 = Convert.ToBase64String(kemSecret), agreementSecretBase64 = Convert.ToBase64String(agreementSecret) },
            Json, cancellationToken);
        var issued = await ReadAsync(answered, "issue the composite certificate", cancellationToken);
        return (issued.GetProperty("certificatePem").GetString()!, issued.GetProperty("serial").GetString() ?? string.Empty);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage answer, string what, CancellationToken cancellationToken)
    {
        if (answer.IsSuccessStatusCode)
        {
            return await answer.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
        }

        string? code = null;
        try
        {
            code = (await answer.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken)).GetProperty("errorCode").GetString();
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException)
        {
            // Not a problem document: the status alone names it.
        }

        throw new CliException($"The certificate authority refused to {what}: {(int)answer.StatusCode}{(code is null ? string.Empty : $" {code}")}.");
    }

    public static HttpClient Client(string secret)
    {
        var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        return http;
    }
}
