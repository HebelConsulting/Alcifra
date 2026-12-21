using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.ApiClient.Offline;

namespace Alcifra.ApiClient;

/// <summary>
/// The client's half of Possession binding for an OFFLINE-SIGNING certificate (ADR 1230): ask for a signing challenge,
/// sign its nonce with the signing key (the one prompt this flow needs) and hand the proof to the enrolment.
/// A signing-only key cannot open the reader envelope challenge.
/// </summary>
public static class CertificateSigningPossession
{
    /// <summary>What an enrolment sends as <c>signingPossession</c>.</summary>
    public sealed record Proof(string Token, string Nonce, string Signature);

    public static async Task<Proof> ProveAsync(ApiCore core, string certificatePem, IOfflineSigningKey key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        using var offered = X509Certificate2.CreateFromPem(certificatePem);
        if (!string.Equals(
                Convert.ToHexString(SHA256.HashData(offered.RawData)),
                Convert.ToHexString(SHA256.HashData(key.Certificate.RawData)),
                StringComparison.OrdinalIgnoreCase))
        {
            throw new OfflineSigningException("The signing key's certificate is not the certificate being enrolled.");
        }

        using var response = await core.Http.PostAsJsonAsync(
            await core.RootHrefAsync("certificateChallenge", cancellationToken),
            new { certificatePem, purpose = "offlineSigning" }, cancellationToken);
        response.EnsureSuccessStatusCode();
        var challenge = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var nonce = challenge.TryGetProperty("nonce", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        var token = challenge.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        if (nonce is not { Length: > 0 } || token is not { Length: > 0 })
        {
            throw new OfflineSigningException("The signing challenge carried no nonce or token.");
        }

        var nonceBytes = Convert.FromBase64String(nonce);
        var algorithm = OfflineSignature.AlgorithmFor(key.Certificate);
        var signature = await key.SignAsync(algorithm, nonceBytes, cancellationToken);
        return new Proof(token, nonce, Convert.ToBase64String(signature));
    }
}
