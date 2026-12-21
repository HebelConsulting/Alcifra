using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Alcifra.Api.Errors.Exceptions.Certificates;
using Alcifra.ApiClient.Offline;

namespace Alcifra.Api.Certificates;

/// <summary>
/// The signed nonce proving possession of an OFFLINE-SIGNING key (ADR 1230): a signing-only certificate cannot open
/// the reader envelope challenge, so the server issues a random nonce to sign and verifies the signature with the
/// certificate's public key.
/// </summary>
public sealed record SigningPossessionProof(string Token, string Nonce, string Signature);

/// <summary>Stateless signing-possession challenge tokens, valid five minutes and bound to tenant, user and certificate.</summary>
public sealed class CertificateSigningChallenge(IDataProtectionProvider protection, TimeProvider clock)
{
    private const string Purpose = "Alcifra.Certificates.SigningPossessionChallenge.v1";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    private sealed record Claims(Guid Tenant, Guid User, string Thumbprint, string NonceHash, DateTimeOffset Until);

    /// <summary>The base64 nonce to sign, and the token to return with the signature.</summary>
    public (string Nonce, string Token) Issue(Guid tenant, Guid user, X509Certificate2 certificate)
    {
        var nonce = RandomNumberGenerator.GetBytes(32);
        var claims = new Claims(tenant, user, certificate.Thumbprint, Hash(nonce), clock.GetUtcNow().Add(Lifetime));
        return (Convert.ToBase64String(nonce), protection.CreateProtector(Purpose).Protect(JsonSerializer.Serialize(claims)));
    }

    /// <summary>Verifies the signed nonce against the certificate's signing key; each refusal is its own exception.</summary>
    public void Verify(SigningPossessionProof proof, Guid tenant, Guid user, X509Certificate2 certificate)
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

        byte[] nonce;
        byte[] signature;
        try
        {
            nonce = Convert.FromBase64String(proof.Nonce);
            signature = Convert.FromBase64String(proof.Signature);
        }
        catch (FormatException)
        {
            throw new CertificateSigningProofInvalidException();
        }

        if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(Hash(nonce)), Convert.FromHexString(claims.NonceHash)))
        {
            throw new CertificateSigningProofInvalidException();
        }

        try
        {
            var algorithm = OfflineSignature.AlgorithmFor(certificate);
            if (!OfflineSignature.Verify(certificate, algorithm, nonce, signature))
            {
                throw new CertificateSigningProofInvalidException();
            }
        }
        catch (OfflineSigningException)
        {
            throw new CertificateSigningProofInvalidException();
        }
    }

    private static string Hash(byte[] nonce) => Convert.ToHexString(SHA256.HashData(nonce));
}
