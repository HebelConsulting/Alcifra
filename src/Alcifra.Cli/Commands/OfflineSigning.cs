using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;
using Microsoft.Extensions.Logging;

namespace Alcifra.Cli.Commands;

/// <summary>
/// The CLI's offline-signing key path (ADR 1230, ADR 1246): the device's enrolled <c>OfflineSigning</c> certificate
/// must be present on a card this computer can read, and every signature asks for that card's PIN through the shared
/// fresh-presence path — never inherited from a reading session, never cached. With no usable key the refusal is the
/// exact enrolment command to run.
/// </summary>
internal static class OfflineSigning
{
    private const string PurposeName = "offlineSigning";

    /// <summary>The SHA-256 thumbprint, uppercase hex, the certificate registry names a certificate by (ADR 0793).</summary>
    public static string ThumbprintOf(X509Certificate2 certificate) => EnvelopeOpener.Sha256Thumbprint(certificate);

    /// <summary>
    /// Resolves the enrolled offline-signing certificate that a configured card holds. When none matches, throws a
    /// <see cref="CliException"/> that names the situation and the enrolment command to run — never a generic refusal.
    /// </summary>
    public static async Task<IOfflineSigningKey> ResolveAsync(ApiCore core, ILogger logger, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(core);
        var enrolled = await new EnrolledCertificatesClient(core).GetMineAsync(cancellationToken);
        var signing = enrolled
            .Where(e => e.RevokedAt is null && string.Equals(e.Purpose, PurposeName, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.NotAfter)
            .ToList();
        var cards = CardCertificates.ReadConfigured().Certificates;
        foreach (var certificate in signing)
        {
            var card = cards.FirstOrDefault(c =>
                string.Equals(ThumbprintOf(c.Certificate), certificate.Thumbprint, StringComparison.OrdinalIgnoreCase));
            if (card is null)
            {
                continue;
            }

            logger.LogDebug("Using the offline-signing card certificate {Label} ({Thumbprint}) on device {DeviceSerial}.",
                certificate.Label, certificate.Thumbprint, card.TokenSerial);
            var deviceId = certificate.DeviceId is { } bound && bound != Guid.Empty
                ? bound
                : OfflineDeviceIdentity.Current().DeviceId;
            return new CardOfflineSigningKey(card, deviceId);
        }

        throw new CliException(DescribeMissing(core.RootUrl, signing));
    }

    /// <summary>Describes why no signing key was found, with the exact enrolment command when none is enrolled.</summary>
    public static string DescribeMissing(string apiRoot, IReadOnlyList<EnrolledCertificatesClient.Enrolled> signing)
    {
        var (deviceId, deviceName) = OfflineDeviceIdentity.Current();
        if (signing.Count == 0)
        {
            return "No offline-signing certificate is enrolled for you on this device.\n"
                + "Enrol a card's digital-signature certificate for offline signing (its key usage must be DigitalSignature only):\n"
                + $"  alcifra certificate enrol <certificate.pem> --purpose offline-signing --device-id {deviceId:D} --device-name \"{deviceName}\" --attestation <attestation.pem> --url {apiRoot}\n"
                + "Then insert the card in the reader and run the sync again.";
        }

        var labels = string.Join(", ", signing.Select(e => e.Label is { Length: > 0 } label
            ? $"{label} ({e.Thumbprint})"
            : e.Thumbprint));
        return $"Your enrolled offline-signing certificate is not on a card this computer can read: {labels}.\n"
            + "Insert the card that holds it (and check that its PKCS#11 module is in the configured modules), then run the sync again.";
    }

    /// <summary>The PIN prompt for one signing batch: one hidden read per signature, never logged or kept.</summary>
    public static Func<CardBeingUnlocked, Task<string?>> PromptFor(ILogger logger) => card =>
        Task.FromResult(OfflineCliHost.PinReader($"PIN for {card.TokenLabel} ({card.ObjectLabel}):", logger));
}
