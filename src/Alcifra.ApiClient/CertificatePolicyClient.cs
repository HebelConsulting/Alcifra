using System.Net.Http.Json;
using System.Text.Json;

namespace Alcifra.ApiClient;

/// <summary>
/// What a phone's reader key must demand of its user before it works (core ADR 1127, #2575): the tenant's floor, as the
/// certificate policy publishes it — <c>none</c> (the device's unlock is the presence check), <c>everyUse</c> (a prompt
/// before every use) or <c>window</c> (one prompt, then a validity window of <paramref name="WindowSeconds"/>).
/// </summary>
public sealed record PhoneKeyRegime(string Regime, int? WindowSeconds)
{
    /// <summary>What an installation that predates #2575 answers, and the product's default: no prompt.</summary>
    public static readonly PhoneKeyRegime None = new("none", null);

    public bool IsEveryUse => string.Equals(Regime, "everyUse", StringComparison.Ordinal);

    public bool IsWindow => string.Equals(Regime, "window", StringComparison.Ordinal);
}

/// <summary>
/// The certificate policy, read where a phone needs its answer BEFORE generating its key (#2575): the keystore fixes a
/// key's authentication requirement at generation, so the regime has to be known first. Followed from the root's
/// <c>certificatePolicy</c> rel; the EFFECTIVE answer is read — the module's where the administrator chose the module as
/// the home, else the stored policy's.
/// </summary>
public sealed class CertificatePolicyClient(ApiCore core)
{
    /// <summary>
    /// The regime this phone must apply. An installation without the rel or the field answers <see cref="PhoneKeyRegime.None"/>
    /// (the product's default before #2575). A server that cannot be reached THROWS: a policy the client could not read
    /// must stop the generation, not be guessed at—silently generating a weaker key than the tenant requires is the one
    /// failure this must never have.
    /// </summary>
    public async Task<PhoneKeyRegime> GetPhoneKeyRegimeAsync(CancellationToken cancellationToken = default)
    {
        string href;
        try
        {
            href = await core.RootHrefAsync("certificatePolicy", cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return PhoneKeyRegime.None;   // an installation without the rel predates the field too
        }

        using var response = await core.Http.GetAsync(href, cancellationToken);
        response.EnsureSuccessStatusCode();
        var policy = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var regime = policy.TryGetProperty("effectivePhoneKeyAuthentication", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
        var seconds = policy.TryGetProperty("effectivePhoneKeyAuthenticationWindowSeconds", out var window) && window.ValueKind == JsonValueKind.Number
            ? window.GetInt32()
            : (int?)null;
        return regime is { Length: > 0 } ? new PhoneKeyRegime(regime, seconds) : PhoneKeyRegime.None;
    }
}
