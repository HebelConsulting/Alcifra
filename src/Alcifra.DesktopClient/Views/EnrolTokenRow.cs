using Alcifra.ApiClient;
using Alcifra.HardwareKeys;

namespace Alcifra.DesktopClient.Views;

/// <summary>
/// One certificate on a card or token, as the inline token list of "Enrol a certificate" shows it.
/// </summary>
/// <remarks>
/// The list is the former "Certificate on a card or token" dialog now living directly in the enrolment window
/// (#2843): the row says what to register, whether it is already enrolled (green check) and, when an old
/// enrolment still lacks its attestation, that re-enrolling it from the token is the way back.
/// </remarks>
public sealed record EnrolTokenRow(
    string Subject,
    string Device,
    string Concern,
    string Pem,
    EnrolledCertificatesClient.KeyAttestation? Attestation,
    string KeyNamePrefill,
    string EnrolledLabel,
    bool IsEnrolled,
    bool IsUnattestedEnrolment,
    CardCertificates.Found? Card = null,
    CardCertificateUse Use = CardCertificateUse.Reader,
    string? PurposeLabel = null)
{
    /// <summary>The key's algorithm and size, e.g. <c>EC P-256</c> or <c>RSA 2048</c>.</summary>
    public string? KeyAlgorithm { get; init; }

    /// <summary>Whether this row enrols as an offline-signing key rather than a reader certificate.</summary>
    public bool IsOfflineSigning => Use == CardCertificateUse.OfflineSigning;

    /// <summary>The row's shared display data.</summary>
    public KeyRowModel KeyRow => new(
        Subject,
        null,
        string.IsNullOrEmpty(KeyAlgorithm) ? PurposeLabel : $"{PurposeLabel} · {KeyAlgorithm}",
        Device,
        Concern,
        Concern.Length > 0);

    public bool HasPurpose => PurposeLabel is { Length: > 0 };

    /// <summary>Whether there is anything to warn about — drives the amber line's visibility.</summary>
    public bool HasConcern => Concern.Length > 0;

    /// <summary>The name an existing enrolment is kept under; the token's label only when the server stored none.</summary>
    public string ExistingLabel => EnrolledLabel.Length > 0 ? EnrolledLabel : KeyNamePrefill;
}
