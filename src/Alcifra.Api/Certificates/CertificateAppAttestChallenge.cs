using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Alcifra.Api.Errors.Exceptions.Certificates;

namespace Alcifra.Api.Certificates;

/// <summary>What an enrolment carries to prove it is our iOS app on genuine hardware (#385, core ADR 1129): the App Attest
/// attestation object (base64 CBOR) and the challenge's token.</summary>
public sealed record AppAttestProof(string Attestation, string Token);

/// <summary>
/// The freshness challenge of the App Attest gate (#385, ADR 1129): a random nonce the client feeds to Apple as its
/// <c>clientDataHash</c> (<c>SHA256(nonce)</c>), carried back inside a Data-Protection token bound to the tenant, the
/// user and the certificate being enrolled — so a genuine attestation cannot be replayed for another enrolment.
/// </summary>
/// <remarks>Stateless like the possession challenge (ADR 1061): the token carries everything, and a replay inside the
/// window only proves the same device for the same user and certificate again.</remarks>
public sealed class CertificateAppAttestChallenge(IDataProtectionProvider protection, TimeProvider clock)
{
    private const string Purpose = "Alcifra.Certificates.AppAttestChallenge.v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private sealed record Claims(Guid Tenant, Guid User, string Thumbprint, string Nonce, DateTimeOffset Until);

    /// <summary>The nonce (base64) to hash for Apple, and the token to return with the attestation.</summary>
    public (string Nonce, string Token)
        Issue(Guid tenant, Guid user, X509Certificate2 certificate)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var claims = new Claims(tenant, user, certificate.Thumbprint, nonce, clock.GetUtcNow().Add(Lifetime));
        return (nonce, protection.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(claims)));
    }

    /// <summary>Refuses, each with its own exception, anything but this user's answer for this certificate in time.</summary>
    public byte[] Verify(AppAttestProof proof, Guid tenant, Guid user, X509Certificate2 certificate)
    {
        Claims claims;
        try
        {
            claims = JsonSerializer.Deserialize<Claims>(protection.CreateProtector(Purpose).Unprotect(proof.Token))
                ?? throw new CertificateChallengeForeignException();
        }
        catch (Exception e) when (e is CryptographicException or JsonException or FormatException)
        {
            throw new CertificateChallengeForeignException();
        }

        if (claims.Tenant != tenant || claims.User != user)
        {
            throw new CertificateChallengeForeignException();
        }

        if (clock.GetUtcNow() > claims.Until)
        {
            throw new CertificateChallengeExpiredException();
        }

        if (!string.Equals(claims.Thumbprint, certificate.Thumbprint, StringComparison.OrdinalIgnoreCase))
        {
            throw new CertificateChallengeOtherCertificateException();
        }

        return Convert.FromBase64String(claims.Nonce);
    }
}
