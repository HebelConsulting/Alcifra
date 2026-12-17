using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;

namespace Alcifra.UnitTests.Certificates;

// Android key-attestation evidence (#2097, ADR 1121): Google's statement, from the keystore's certificate chain and the
// key-description extension on its leaf, that a key lives in secure hardware. Each refusal by name — a soft key, an
// imported key, another key, a broken chain, an unknown root — and one dispatch case proving the format names the
// verifier.
//
// The chains are generated per test, never shipped: an RSA root and batch CA in the shapes a device carries, and the
// key-description extension built with AsnWriter to the schema source.android.com publishes.
public class AndroidKeyAttestationVerifierTests
{
    private const string KeyDescriptionOid = "1.3.6.1.4.1.11129.2.1.17";
    private static readonly DateTimeOffset From = DateTimeOffset.UtcNow.AddDays(-1);
    private static readonly DateTimeOffset Until = DateTimeOffset.UtcNow.AddYears(10);

    private enum Level
    {
        Software = 0,
        TrustedEnvironment = 1,
        StrongBox = 2,
    }

    [Fact]
    public void A_StrongBox_key_verifies_and_the_reason_names_it()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Verified, verdict.Outcome);
        Assert.Equal(AttestationCatalogue.Thumbprint(chain.Root), verdict.RootThumbprint);
        Assert.Contains("StrongBox", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_TEE_key_verifies_too()
    {
        // StrongBox is the discrete secure chip; the TEE is the other hardware-backed keystore Google attests, and most
        // phones have no StrongBox (owner-decided 2026-12-01: both count).
        using var chain = Chain.Create(Level.TrustedEnvironment, origin: 0);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Verified, verdict.Outcome);
        Assert.Contains("trusted environment", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_software_level_key_is_refused()
    {
        using var chain = Chain.Create(Level.Software, origin: 0);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("software", verdict.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_imported_key_is_refused()
    {
        // The PIV rule (ADR 0963): a key that was ever outside the hardware cannot be attested as hardware-generated —
        // the attestation would launder its earlier life (owner-decided 2026-12-01).
        using var chain = Chain.Create(Level.StrongBox, origin: 2);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("generated in the secure hardware", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_key_description_that_states_no_origin_is_refused()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: null);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains("no origin", verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_key_is_a_key_mismatch()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0);
        using var another = chain.EnrolledWithADifferentKey();

        var verdict = Verify(chain, enrolled: another);

        Assert.Equal(AttestationOutcome.KeyMismatch, verdict.Outcome);
    }

    [Fact]
    public void A_chain_that_does_not_reach_a_known_root_is_unknown()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0, name: "Ours");
        using var other = Chain.Create(Level.StrongBox, origin: 0, name: "Theirs");

        var verdict = Verify(chain, anchors: other.Anchors());

        Assert.Equal(AttestationOutcome.RootUnknown, verdict.Outcome);
    }

    [Fact]
    public void A_tampered_chain_is_signature_invalid()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0);

        var verdict = Verify(chain, intermediatePem: chain.TamperedBatchPem());

        Assert.Equal(AttestationOutcome.SignatureInvalid, verdict.Outcome);
    }

    [Fact]
    public void A_leaf_without_the_key_description_is_refused()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0, withDescription: false);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Malformed, verdict.Outcome);
        Assert.Contains(KeyDescriptionOid, verdict.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_attested_user_authentication_facts_are_read_from_the_authorization_list()
    {
        using var everyUse = Chain.Create(Level.StrongBox, origin: 0, userAuthType: 3, authTimeout: 0);
        var every = Verify(everyUse);
        Assert.Equal(AttestationOutcome.Verified, every.Outcome);
        Assert.Equal(3, every.UserAuthType);
        Assert.Equal(0, every.AuthTimeoutSeconds);

        using var window = Chain.Create(Level.TrustedEnvironment, origin: 0, userAuthType: 1, authTimeout: 90);
        var timed = Verify(window);
        Assert.Equal(AttestationOutcome.Verified, timed.Outcome);
        Assert.Equal(1, timed.UserAuthType);
        Assert.Equal(90, timed.AuthTimeoutSeconds);
    }

    [Fact]
    public void A_key_that_states_no_auth_required_records_zero_and_no_timeout()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0, noAuthRequired: true);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Verified, verdict.Outcome);
        Assert.Equal(0, verdict.UserAuthType);
        Assert.Null(verdict.AuthTimeoutSeconds);
    }

    [Fact]
    public void A_key_description_without_user_authentication_facts_leaves_them_null()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0);

        var verdict = Verify(chain);

        Assert.Equal(AttestationOutcome.Verified, verdict.Outcome);
        Assert.Null(verdict.UserAuthType);
        Assert.Null(verdict.AuthTimeoutSeconds);
    }

    [Fact]
    public void The_dispatch_verifies_android_evidence_and_refuses_an_unknown_format_by_name()
    {
        using var chain = Chain.Create(Level.StrongBox, origin: 0);

        Assert.True(AttestationTrust.VerifyAgainst(chain.Evidence("android-key"), chain.Enrolled, chain.Anchors()).Verified);

        var unknown = AttestationTrust.VerifyAgainst(chain.Evidence("tpm"), chain.Enrolled, chain.Anchors());
        Assert.Equal(AttestationOutcome.Malformed, unknown.Outcome);
        Assert.Contains("android-key", unknown.Reason, StringComparison.Ordinal);
        Assert.Contains("piv", unknown.Reason, StringComparison.Ordinal);
    }

    private static AttestationVerdict Verify(
        Chain chain, X509Certificate2? enrolled = null, IReadOnlyList<AttestationAnchor>? anchors = null, string? intermediatePem = null) =>
        AndroidKeyAttestationVerifier.Verify(
            new AttestationEvidence("android-key", chain.LeafPem, intermediatePem ?? chain.BatchPem, "9d"),
            enrolled ?? chain.Enrolled,
            anchors ?? chain.Anchors(),
            []);

    /// <summary>A generated chain in the shape a keystore returns — root → batch CA → the key's certificate — with the key description on the leaf.</summary>
    private sealed class Chain : IDisposable
    {
        private readonly RSA _rootKey;
        private readonly RSA _batchKey;
        private readonly ECDsa _readerKey;

        private Chain(
            RSA rootKey,
            RSA batchKey,
            ECDsa readerKey,
            X509Certificate2 root,
            X509Certificate2 batch,
            X509Certificate2 leaf,
            X509Certificate2 enrolled)
        {
            (_rootKey, _batchKey, _readerKey) = (rootKey, batchKey, readerKey);
            (Root, Batch, Leaf, Enrolled) = (root, batch, leaf, enrolled);
        }

        public X509Certificate2 Root { get; }

        public X509Certificate2 Batch { get; }

        public X509Certificate2 Leaf { get; }

        /// <summary>The certificate being enrolled: another certificate carrying the leaf's key.</summary>
        public X509Certificate2 Enrolled { get; }

        public string LeafPem => Leaf.ExportCertificatePem();

        public string BatchPem => Batch.ExportCertificatePem();

        public AttestationEvidence Evidence(string format) => new(format, LeafPem, BatchPem, "9d");

        public IReadOnlyList<AttestationAnchor> Anchors() => [new(AttestationCatalogue.Thumbprint(Root), Root)];

        public static Chain Create(
            Level level, int? origin, bool withDescription = true, string name = "Test",
            int? userAuthType = null, int? authTimeout = null, bool noAuthRequired = false)
        {
            var rootKey = RSA.Create(2048);
            var rootRequest = new CertificateRequest($"CN={name} Android Attestation Root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var root = rootRequest.CreateSelfSigned(From, Until);

            var batchKey = RSA.Create(2048);
            var batchRequest = new CertificateRequest($"CN={name} Android Attestation Batch", batchKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            batchRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            var batch = batchRequest.Create(root.SubjectName, X509SignatureGenerator.CreateForRSA(rootKey, RSASignaturePadding.Pkcs1), From, Until, RandomNumberGenerator.GetBytes(8));

            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var leaf = Bind(batch, batchKey, key, withDescription ? KeyDescription(level, origin, userAuthType, authTimeout, noAuthRequired) : null);
            var enrolled = Bind(batch, batchKey, key, keyDescription: null);

            return new Chain(rootKey, batchKey, key, root, batch, leaf, enrolled);
        }

        /// <summary>A certificate for a DIFFERENT key, from the same batch: the mismatch case.</summary>
        public X509Certificate2 EnrolledWithADifferentKey() => Bind(Batch, _batchKey, ECDsa.Create(ECCurve.NamedCurves.nistP256), keyDescription: null);

        /// <summary>The batch CA with its signature bytes corrupted — the chain no longer verifies to the root.</summary>
        public string TamperedBatchPem()
        {
            var bytes = Batch.RawData.ToArray();
            bytes[^5] ^= 0x5A;   // inside the signature value
            return PemEncoding.WriteString("CERTIFICATE", bytes);
        }

        private static X509Certificate2 Bind(X509Certificate2 issuer, RSA issuerKey, ECDsa readerKey, byte[]? keyDescription)
        {
            var request = new CertificateRequest("CN=Test phone key", readerKey, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyAgreement, critical: false));
            if (keyDescription is not null)
            {
                request.CertificateExtensions.Add(new X509Extension(KeyDescriptionOid, keyDescription, critical: false));
            }

            return request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
                From, Until, RandomNumberGenerator.GetBytes(8));
        }

        /// <summary>
        /// The key description to the published schema: version and level pairs, the challenge and unique id, and the two
        /// authorization lists, the origin stated (when given) in the TEE-enforced one.
        /// </summary>
        private static byte[] KeyDescription(
            Level level, int? origin, int? userAuthType, int? authTimeout, bool noAuthRequired)
        {
            var writer = new AsnWriter(AsnEncodingRules.DER);
            using (writer.PushSequence())
            {
                writer.WriteInteger(200);                                        // attestationVersion
                writer.WriteEnumeratedValue(level);                              // attestationSecurityLevel
                writer.WriteInteger(4);                                          // keymasterVersion
                writer.WriteEnumeratedValue(level);                              // keymasterSecurityLevel
                writer.WriteOctetString(RandomNumberGenerator.GetBytes(16));     // attestationChallenge
                writer.WriteOctetString([]);                                     // uniqueId
                using (writer.PushSequence())
                {
                    // softwareEnforced: nothing stated.
                }

                using (writer.PushSequence())
                {
                    if (origin is { } value)
                    {
                        // origin is [702] EXPLICIT INTEGER in the attestation schema (only SecurityLevel is an ENUMERATED).
                        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 702, isConstructed: true)))
                        {
                            writer.WriteInteger(value);
                        }
                    }

                    if (noAuthRequired)
                    {
                        // [503] EXPLICIT NULL: presence states that no user authentication is required (#2575).
                        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 503, isConstructed: true)))
                        {
                            writer.WriteNull();
                        }
                    }

                    if (userAuthType is { } type)
                    {
                        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 504, isConstructed: true)))
                        {
                            writer.WriteInteger(type);
                        }
                    }

                    if (authTimeout is { } timeout)
                    {
                        using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 505, isConstructed: true)))
                        {
                            writer.WriteInteger(timeout);
                        }
                    }
                }
            }

            return writer.Encode();
        }

        public void Dispose()
        {
            Root.Dispose();
            Batch.Dispose();
            Leaf.Dispose();
            Enrolled.Dispose();
            _rootKey.Dispose();
            _batchKey.Dispose();
            _readerKey.Dispose();
        }
    }
}
