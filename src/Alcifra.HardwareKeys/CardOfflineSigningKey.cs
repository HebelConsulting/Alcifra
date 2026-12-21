using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.ApiClient.Offline;

namespace Alcifra.HardwareKeys;

/// <summary>
/// An enrolled card certificate used as the device's offline-signing key (ADR 1230): every <see cref="SignAsync"/> opens a
/// fresh logged-in session (asking for the PIN and letting the card check it), signs inside the module's gate, and closes
/// the session again. The reading session's cached login never authorises a signature.
/// </summary>
public sealed class CardOfflineSigningKey : IOfflineSigningKey
{
    private readonly string _modulePath;
    private readonly string _tokenSerial;
    private readonly string _tokenLabel;
    private readonly string _objectLabel;
    private readonly byte[]? _keyId;

    public CardOfflineSigningKey(CardCertificates.Found found, Guid deviceId)
    {
        ArgumentNullException.ThrowIfNull(found);
        if (deviceId == Guid.Empty)
        {
            throw new ArgumentException("A signing key needs a device id.", nameof(deviceId));
        }

        Certificate = found.Certificate;
        DeviceId = deviceId;
        _modulePath = found.ModulePath;
        _tokenSerial = found.TokenSerial;
        _tokenLabel = found.TokenLabel;
        _objectLabel = found.ObjectLabel;
        _keyId = found.KeyId;
    }

    public X509Certificate2 Certificate { get; }

    public Guid DeviceId { get; }

    public async Task<byte[]> SignAsync(OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!OfflineSignature.Matches(Certificate, algorithm))
        {
            throw new OfflineSigningException($"The card certificate's key does not match {algorithm}.");
        }

        if (_modulePath.Length == 0)
        {
            throw new OfflineSigningException("The card certificate names no PKCS#11 module to sign with.");
        }

        var signature = await CardModule.UseModuleAsync<byte[]?>(
            _modulePath,
            async library => await CardSession.SignWithFreshPresenceAsync(library, _tokenSerial, _tokenLabel, _objectLabel, _keyId, algorithm, data, cancellationToken),
            null);
        return signature ?? throw new OfflineSigningException(CardModule.LastFailure?.Message ?? "The card's PKCS#11 module could not sign.");
    }
}

/// <summary>How a certificate found on a card can be used (ADR 1230): an envelope reader, an offline signer, or neither.</summary>
public enum CardCertificateUse
{
    None,
    Reader,
    OfflineSigning,
}

public static class CardCertificateUses
{
    private const X509KeyUsageFlags EnvelopeUsages =
        X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement
        | X509KeyUsageFlags.DataEncipherment | X509KeyUsageFlags.EncipherOnly | X509KeyUsageFlags.DecipherOnly;

    private const X509KeyUsageFlags ReceivesEnvelope =
        X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement;

    /// <summary>
    /// The certificate's use according to the same product key-usage rules enrolment enforces. A dual-use certificate
    /// (DigitalSignature plus KeyAgreement/KeyEncipherment) is a READER only: key separation refuses it as a signer.
    /// </summary>
    public static CardCertificateUse UseOf(X509Certificate2 certificate)
    {
        var usage = certificate.Extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        var envelope = usage is null || (usage.KeyUsages & ReceivesEnvelope) != 0;
        var signing = usage is not null
            && usage.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature)
            && (usage.KeyUsages & EnvelopeUsages) == 0
            && IsSigningAlgorithm(certificate);

        return (envelope, signing) switch
        {
            (true, _) => CardCertificateUse.Reader,
            (_, true) => CardCertificateUse.OfflineSigning,
            _ => CardCertificateUse.None,
        };
    }

    /// <summary>An offline-signing certificate's concern: expiry first, then whether its key can actually sign.</summary>
    public static CardCertificates.Concerns SigningConcern(X509Certificate2 certificate, DateTimeOffset now) =>
        certificate.NotAfter.ToUniversalTime() < now.UtcDateTime ? CardCertificates.Concerns.Expired
        : certificate.NotBefore.ToUniversalTime() > now.UtcDateTime ? CardCertificates.Concerns.NotYetValid
        : UseOf(certificate) == CardCertificateUse.OfflineSigning ? CardCertificates.Concerns.None
        : CardCertificates.Concerns.KeyUsage;

    private static bool IsSigningAlgorithm(X509Certificate2 certificate)
    {
        if (string.Equals(certificate.PublicKey.Oid.Value, "1.3.101.110", StringComparison.Ordinal))
        {
            return false;
        }

        using var rsa = certificate.GetRSAPublicKey();
        if (rsa is not null)
        {
            return rsa.KeySize >= 2048;
        }

        using var ecdsa = certificate.GetECDsaPublicKey();
        return ecdsa?.KeySize is 256 or 384;
    }
}
