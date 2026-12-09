extern alias BouncyCastleCryptography;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Alcifra.Infrastructure.Storage;
using Alcifra.Keys.Envelopes;

namespace Alcifra.UnitTests;

/// <summary>
/// The post-quantum at-rest generation (AlcifraPrivate#2710, service ADR 0021): the core loads the published carrier
/// certificate, seals every DEK to it with the ONE CMS writer, and the envelope opens only with the generation's KEM
/// key. The RSA shape stays for generations minted before the programme.
/// </summary>
public class AtRestPostQuantumKeyTests
{
    private const string ServiceUrl = "http://encryption.invalid";

    [Fact]
    public async Task A_post_quantum_generation_seals_every_DEK_to_its_carrier_certificate()
    {
        using var member = CompositeMember.Create();
        var certificatePem = member.Certificate.ExportCertificatePem();
        var thumbprint = Convert.ToHexStringLower(SHA256.HashData(member.Certificate.RawData));
        var json = JsonSerializer.Serialize(new
        {
            generation = "kek-v2",
            type = "aes-kem",
            publicKeyPem = (string?)null,
            oaepHash = (string?)null,
            wrappingCertificatePem = certificatePem,
            thumbprint,
        });

        var service = ServiceWith(json);
        var (dek, wrappedBase64, generation, reportedThumbprint) = await service.MintDekAsync(CancellationToken.None);

        Assert.Equal("kek-v2", generation);
        Assert.Equal(thumbprint, reportedThumbprint);

        // The wrap opens ONLY with the generation's KEM key — through the same one opener the SERVICE uses.
        using var certificate = X509Certificate2.CreateFromPem(certificatePem);
        var opened = EnvelopeOpener.Open(Convert.FromBase64String(wrappedBase64),
            member.Key(certificate)).Content;
        Assert.Equal(dek, opened);

        // The client-facing shape carries the kind and the certificate, and no RSA field.
        var clientKek = await service.ClientKekAsync(CancellationToken.None);
        Assert.Equal("aes-kem", clientKek.Type);
        Assert.Equal(certificatePem, clientKek.WrappingCertificatePem);
        Assert.Null(clientKek.PublicKeyPem);
    }

    [Fact]
    public async Task A_service_that_predates_the_kind_is_read_as_the_legacy_rsa_shape()
    {
        using var rsa = RSA.Create(2048);
        var json = JsonSerializer.Serialize(new
        {
            generation = "kek-v1",
            publicKeyPem = rsa.ExportSubjectPublicKeyInfoPem(),
            oaepHash = "SHA1",
            thumbprint = "ignored",
        });

        var clientKek = await ServiceWith(json).ClientKekAsync(CancellationToken.None);

        Assert.Equal("rsa", clientKek.Type);
        Assert.Null(clientKek.WrappingCertificatePem);
        Assert.NotNull(clientKek.PublicKeyPem);
    }

    private static AtRestKeyService ServiceWith(string currentJson) =>
        new(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Encryption:ServiceUrl"] = ServiceUrl })
                .Build(),
            new OneClientFactory(new CurrentKekHandler(currentJson)),
            scopeFactory: null!,
            NullLogger<AtRestKeyService>.Instance);

    private sealed class CurrentKekHandler(string currentJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(request.RequestUri!.AbsolutePath == "/api/kek/current"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(currentJson, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
    }

    private sealed class OneClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>A composite ML-KEM-768 + X25519 member as the service's generation holds it (the CA's recipes).</summary>
    private sealed class CompositeMember : IDisposable
    {
        private readonly BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPrivateKeyParameters _mlKem;
        private readonly BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.X25519PrivateKeyParameters _x25519;

        private CompositeMember(X509Certificate2 certificate, BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPrivateKeyParameters mlKem, BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.X25519PrivateKeyParameters x25519) =>
            (Certificate, _mlKem, _x25519) = (certificate, mlKem, x25519);

        public X509Certificate2 Certificate { get; }

        public static CompositeMember Create()
        {
            var random = new BouncyCastleCryptography::Org.BouncyCastle.Security.SecureRandom();
            var kemPair = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.MLKemKeyPairGenerator();
            kemPair.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemKeyGenerationParameters(random, BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemParameters.ml_kem_768));
            var kem = kemPair.GenerateKeyPair();
            var kemPublic = ((BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPublicKeyParameters)kem.Public).GetEncoded();

            var generator = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.X25519KeyPairGenerator();
            generator.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.KeyGenerationParameters(random, 255));
            var pair = generator.GenerateKeyPair();

            var raw = new byte[kemPublic.Length + 32];
            kemPublic.CopyTo(raw, 0);
            ((BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.X25519PublicKeyParameters)pair.Public).GetEncoded().CopyTo(raw, kemPublic.Length);

            // A self-signed carrier, as the service mints it (composite OID, raw concatenated keys).
            var name = new BouncyCastleCryptography::Org.BouncyCastle.Asn1.X509.X509Name("CN=test carrier");
            var signer = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Generators.RsaKeyPairGenerator();
            signer.Init(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.RsaKeyGenerationParameters(BouncyCastleCryptography::Org.BouncyCastle.Math.BigInteger.ValueOf(0x10001), random, 2048, 25));
            var signerPair = signer.GenerateKeyPair();
            var certificate = new BouncyCastleCryptography::Org.BouncyCastle.X509.X509V3CertificateGenerator();
            certificate.SetSerialNumber(BouncyCastleCryptography::Org.BouncyCastle.Math.BigInteger.Arbitrary(128));
            certificate.SetIssuerDN(name);
            certificate.SetSubjectDN(name);
            certificate.SetNotBefore(DateTime.UtcNow.AddDays(-1));
            certificate.SetNotAfter(DateTime.UtcNow.AddYears(1));
            certificate.SetSubjectPublicKeyInfo(new BouncyCastleCryptography::Org.BouncyCastle.Asn1.X509.SubjectPublicKeyInfo(
                new BouncyCastleCryptography::Org.BouncyCastle.Asn1.X509.AlgorithmIdentifier(new BouncyCastleCryptography::Org.BouncyCastle.Asn1.DerObjectIdentifier("1.3.6.1.5.5.7.6.58")), new BouncyCastleCryptography::Org.BouncyCastle.Asn1.DerBitString(raw)));
            var issued = certificate.Generate(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Operators.Asn1SignatureFactory("SHA256withRSA", signerPair.Private));

            return new CompositeMember(X509CertificateLoader.LoadCertificate(issued.GetEncoded()),
                (BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPrivateKeyParameters)kem.Private, (BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.X25519PrivateKeyParameters)pair.Private);
        }

        public IEnvelopeKeyKem Key(X509Certificate2 certificate) => new MemberKey(certificate, _mlKem, _x25519);

        public void Dispose() => Certificate.Dispose();

        private sealed class MemberKey(X509Certificate2 certificate, BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemPrivateKeyParameters mlKem, BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.X25519PrivateKeyParameters x25519)
            : IEnvelopeKeyKem
        {
            public X509Certificate2 Certificate { get; } = certificate;

            public void Unlock()
            {
            }

            public byte[] Decapsulate(byte[] ciphertext)
            {
                var kem = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Kems.MLKemDecapsulator(BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.MLKemParameters.ml_kem_768);
                kem.Init(mlKem);
                var secret = new byte[kem.SecretLength];
                kem.Decapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);
                return secret;
            }

            public byte[] AgreeX25519(byte[] ephemeralPublicKey)
            {
                var agreement = new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Agreement.X25519Agreement();
                agreement.Init(x25519);
                var shared = new byte[agreement.AgreementSize];
                agreement.CalculateAgreement(new BouncyCastleCryptography::Org.BouncyCastle.Crypto.Parameters.X25519PublicKeyParameters(ephemeralPublicKey), shared, 0);
                return shared;
            }

            public byte[] Agree(byte[] originatorPoint) => throw new NotSupportedException("a KEM member does no ECDH recipient.");

            public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) =>
                throw new NotSupportedException("a KEM member does no key transport.");
        }
    }
}
