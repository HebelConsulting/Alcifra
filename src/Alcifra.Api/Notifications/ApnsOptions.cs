namespace Alcifra.Api.Notifications;

/// <summary>
/// The installation's Apple Push Notification service credentials (core #1805): token-based APNs, with a key from the
/// developer account. Unset, the installation sends no APNs pushes and offers none (iPhones then get notifications only
/// while the app is open). Partly set is refused in production (ProductionReadinessValidator): a half-configured
/// sender would fail every push silently.
/// </summary>
public sealed class ApnsOptions
{
    public const string SectionName = "Apns";

    /// <summary>The APNs key's id (ten characters, from the developer account's Keys page).</summary>
    public string? KeyId { get; set; }

    /// <summary>The developer team's id, the token's issuer.</summary>
    public string? TeamId { get; set; }

    /// <summary>The key itself, the <c>.p8</c> file's PEM content. A secret: from OpenBao where configured, never logged (ADR 0886).</summary>
    public string? PrivateKeyPem { get; set; }

    /// <summary>Whether all three are set: only then does the installation send through APNs and offer it to phones.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(KeyId) && !string.IsNullOrWhiteSpace(TeamId) && !string.IsNullOrWhiteSpace(PrivateKeyPem);

    /// <summary>Whether some but not all are set — refused in production rather than sent with nothing.</summary>
    public bool IsPartlyConfigured =>
        !IsConfigured && (!string.IsNullOrWhiteSpace(KeyId) || !string.IsNullOrWhiteSpace(TeamId) || !string.IsNullOrWhiteSpace(PrivateKeyPem));

    /// <summary>
    /// The VENDOR RELAY's address (owner decision 2026-12-05, core #2616): an installation running the official
    /// (vendor-signed) app cannot hold the vendor team's APNs key, so its pushes go through the relay the vendor runs.
    /// Set together with <see cref="RelayToken"/>, or not at all.
    /// </summary>
    public string? RelayUrl { get; set; }

    /// <summary>This installation's id in the vendor's relay list, issued with the credential — the caller names itself
    /// so the relay can find the right secret.</summary>
    public string? RelayInstallation { get; set; }

    /// <summary>The installation's relay credential, issued by the vendor. A secret: from OpenBao where configured,
    /// never logged (ADR 0886).</summary>
    public string? RelayToken { get; set; }

    /// <summary>Whether the relay carries this installation's iPhone and iPad pushes (no local key, all three set).</summary>
    public bool UsesRelay =>
        !IsConfigured
        && !string.IsNullOrWhiteSpace(RelayUrl) && !string.IsNullOrWhiteSpace(RelayToken) && !string.IsNullOrWhiteSpace(RelayInstallation);

    /// <summary>Whether some but not all of the relay's three are set — refused in production like a half-set local key.</summary>
    public bool IsRelayPartlyConfigured
    {
        get
        {
            var set = new[] { RelayUrl, RelayToken, RelayInstallation }.Count(value => !string.IsNullOrWhiteSpace(value));
            return set is > 0 and < 3;
        }
    }
}
