using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.EndToEndTests;

// Offline-signing identity and signed write-back verification (ADR 1230, slice 2): a signing certificate has its own
// purpose, self-service switch and stable device binding; possession is proved by signing a nonce; and a signed batch
// verifies through the root's `offlineSyncVerify` rel without applying anything.
public partial class CertificateEnrolmentTests
{
    [Fact]
    public async Task Offline_signing_enrolment_is_a_separate_purpose_bound_to_one_device_per_user()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            await SetCertificateSettingsAsync(rig, selfService: false, parent: rig.RepoId);
            var root = Links(await TestJson.Get(rig.Admin, "/api"));
            var settingsHref = root["certificateSettings"];
            var settings = await TestJson.Get(rig.Admin, settingsHref);
            Assert.False(settings.GetProperty("offlineSigningSelfServiceEnabled").GetBoolean());

            // The switch is separate from the reader self-service switch: signing on does not turn readers on.
            var switched = await SetOfflineSigningSettingsAsync(rig.Admin, selfService: false, offlineSigning: true, rig.RepoId);
            Assert.False(switched.GetProperty("selfServiceEnabled").GetBoolean());
            Assert.True(switched.GetProperty("offlineSigningSelfServiceEnabled").GetBoolean());
            var selfEnrolments = (await TestJson.Get(rig.Member, "/api/me/self-enrolments"))
                .GetProperty("items").EnumerateArray()
                .Single(i => i.GetProperty("moduleId").GetString() == "core");
            Assert.False(selfEnrolments.GetProperty("enabled").GetBoolean());
            Assert.True(selfEnrolments.GetProperty("offlineSigningSelfServiceEnabled").GetBoolean());
            Assert.Contains("enrol", Links(selfEnrolments).Keys);

            var device = Guid.NewGuid();
            using var signingKey = RSA.Create(2048);
            var signingPem = SigningCertificate("signer", rig.MemberEmail, signingKey);
            var enrolled = await TestJson.Post(rig.Member, root["certificates"], new
            {
                certificatePem = signingPem,
                label = "Work laptop",
                purpose = "offlineSigning",
                deviceId = device,
                deviceName = "Work laptop",
            });
            Assert.Equal("offlineSigning", enrolled.GetProperty("purpose").GetString());
            Assert.Equal(device, enrolled.GetProperty("deviceId").GetGuid());
            Assert.Equal("Work laptop", enrolled.GetProperty("deviceName").GetString());

            // Reader self-service stays off, and the purpose must be one of the two known ones.
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"],
                    new { certificatePem = SelfSigned("reader", rig.MemberEmail), label = "Reader" }),
                HttpStatusCode.Forbidden, "CERTIFICATE_SELF_SERVICE_DISABLED");
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"],
                    new { certificatePem = SelfSigned("reader", rig.MemberEmail), label = "Reader", purpose = "something" }),
                HttpStatusCode.BadRequest, "CERTIFICATE_PURPOSE_UNKNOWN");

            // A signing certificate needs a device, one active certificate per user and device, and no envelope usage.
            using var missingDeviceKey = RSA.Create(2048);
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("signer", rig.MemberEmail, missingDeviceKey),
                    label = "No device",
                    purpose = "offlineSigning",
                }),
                HttpStatusCode.BadRequest, "CERTIFICATE_OFFLINE_SIGNING_DEVICE_REQUIRED");
            using var secondKey = RSA.Create(2048);
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("signer", rig.MemberEmail, secondKey),
                    label = "Second",
                    purpose = "offlineSigning",
                    deviceId = device,
                    deviceName = "Work laptop",
                }),
                HttpStatusCode.Conflict, "CERTIFICATE_OFFLINE_SIGNING_DEVICE_TAKEN");
            using var dualUseKey = RSA.Create(2048);
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("dual", rig.MemberEmail, dualUseKey,
                        X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement),
                    label = "Dual",
                    purpose = "offlineSigning",
                    deviceId = Guid.NewGuid(),
                    deviceName = "Tablet",
                }),
                HttpStatusCode.BadRequest, "CERTIFICATE_REFUSED");
            using var softwareKey = RSA.Create(2048);
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("software", rig.MemberEmail, softwareKey),
                    label = "Software",
                    purpose = "offlineSigning",
                    deviceId = Guid.NewGuid(),
                    deviceName = "Laptop",
                    keyProtection = "software",
                }),
                HttpStatusCode.BadRequest, "CERTIFICATE_REFUSED");

            // Turning reader self-service on and signing off reverses the two: readers enrol, signing needs an admin.
            switched = await SetOfflineSigningSettingsAsync(rig.Admin, selfService: true, offlineSigning: false, rig.RepoId);
            Assert.True(switched.GetProperty("selfServiceEnabled").GetBoolean());
            Assert.False(switched.GetProperty("offlineSigningSelfServiceEnabled").GetBoolean());
            selfEnrolments = (await TestJson.Get(rig.Member, "/api/me/self-enrolments"))
                .GetProperty("items").EnumerateArray()
                .Single(i => i.GetProperty("moduleId").GetString() == "core");
            Assert.True(selfEnrolments.GetProperty("enabled").GetBoolean());
            Assert.False(selfEnrolments.GetProperty("offlineSigningSelfServiceEnabled").GetBoolean());
            Assert.Contains("enrol", Links(selfEnrolments).Keys);
            using var readerKey = RSA.Create(2048);
            var reader = await TestJson.Post(rig.Member, root["certificates"],
                new { certificatePem = SelfSigned("reader", rig.MemberEmail, readerKey), label = "Reader key" });
            Assert.Equal("reader", reader.GetProperty("purpose").GetString());
            using var refusedKey = RSA.Create(2048);
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("signer", rig.MemberEmail, refusedKey),
                    label = "Refused",
                    purpose = "offlineSigning",
                    deviceId = Guid.NewGuid(),
                    deviceName = "Laptop",
                }),
                HttpStatusCode.Forbidden, "CERTIFICATE_SELF_SERVICE_DISABLED");
            using var adminKey = RSA.Create(2048);
            var adminEnrolled = await TestJson.Post(rig.Admin, root["certificates"], new
            {
                certificatePem = SigningCertificate("signer", rig.MemberEmail, adminKey),
                label = "Admin enrolled",
                holder = rig.MemberEmail,
                purpose = "offlineSigning",
                deviceId = Guid.NewGuid(),
                deviceName = "Tablet",
            });
            Assert.Equal("offlineSigning", adminEnrolled.GetProperty("purpose").GetString());

            // One key pair cannot be both an envelope reader and a signing key, under any two certificates.
            using var sharedReaderFirst = RSA.Create(2048);
            await TestJson.Post(rig.Admin, root["certificates"], new
            {
                certificatePem = SigningCertificate("shared reader", rig.MemberEmail, sharedReaderFirst, X509KeyUsageFlags.KeyEncipherment),
                label = "Shared reader",
                holder = rig.MemberEmail,
            });
            await ExpectRefusalAsync(
                await rig.Admin.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("shared signer", rig.MemberEmail, sharedReaderFirst),
                    label = "Shared signer",
                    holder = rig.MemberEmail,
                    purpose = "offlineSigning",
                    deviceId = Guid.NewGuid(),
                    deviceName = "Laptop",
                }),
                HttpStatusCode.Conflict, "CERTIFICATE_KEY_PURPOSE_CONFLICT");

            using var sharedSignerFirst = RSA.Create(2048);
            await TestJson.Post(rig.Admin, root["certificates"], new
            {
                certificatePem = SigningCertificate("shared signer", rig.MemberEmail, sharedSignerFirst),
                label = "Shared signer",
                holder = rig.MemberEmail,
                purpose = "offlineSigning",
                deviceId = Guid.NewGuid(),
                deviceName = "Laptop",
            });
            await ExpectRefusalAsync(
                await rig.Admin.PostAsJsonAsync(root["certificates"], new
                {
                    certificatePem = SigningCertificate("shared reader", rig.MemberEmail, sharedSignerFirst, X509KeyUsageFlags.KeyEncipherment),
                    label = "Shared reader",
                    holder = rig.MemberEmail,
                }),
                HttpStatusCode.Conflict, "CERTIFICATE_KEY_PURPOSE_CONFLICT");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    [Fact]
    public async Task A_signed_batch_proves_its_signing_key_and_rejects_tamper_foreign_callers_and_revocation()
    {
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Environment.SetEnvironmentVariable(VerifyKeyVariable, vendorKey.ExportSubjectPublicKeyInfoPem());
        Environment.SetEnvironmentVariable(LicensesVariable, "1");
        try
        {
            var rig = await RigAsync(vendorKey);
            await SetOfflineSigningSettingsAsync(rig.Admin, selfService: true, offlineSigning: true, rig.RepoId);
            await SetSanMustMatchAccountAsync(rig.Admin, false);   // possession: the member must prove the signing key

            var device = Guid.NewGuid();
            using var signingKey = RSA.Create(2048);
            var signingPem = SigningCertificate("member signer", "signing-card@issuer.example", signingKey);
            using var holding = Holding(signingPem, signingKey);
            var signing = new MemorySigningKey(holding, device);
            var root = Links(await TestJson.Get(rig.Member, "/api"));

            // A signature made with the wrong key is refused and enrols nothing.
            using (var challengeResponse = await rig.Member.PostAsJsonAsync(root["certificateChallenge"],
                       new { certificatePem = signingPem, purpose = "offlineSigning" }))
            {
                Assert.Equal(HttpStatusCode.OK, challengeResponse.StatusCode);
                var challenge = await challengeResponse.Content.ReadFromJsonAsync<JsonElement>();
                Assert.False(string.IsNullOrEmpty(challenge.GetProperty("nonce").GetString()));
                await ExpectRefusalAsync(
                    await rig.Member.PostAsJsonAsync(root["certificates"], new
                    {
                        certificatePem = signingPem,
                        label = "Laptop",
                        purpose = "offlineSigning",
                        deviceId = device,
                        deviceName = "Laptop",
                        signingPossession = new
                        {
                            token = challenge.GetProperty("token").GetString(),
                            nonce = challenge.GetProperty("nonce").GetString(),
                            signature = Convert.ToBase64String(new byte[256]),
                        },
                    }),
                    HttpStatusCode.Forbidden, "CERTIFICATE_SIGNING_PROOF_INVALID");
            }

            // The real flow: the client asks for the signing challenge, signs the nonce once and enrols.
            var core = ApiCore.Over(rig.Member);
            var profile = new ProfileClient(core);
            var selfEnrolment = new ProfileClient.SelfEnrolment("core", "Certificates", true, "/api/certificates", "certificatePem", "label",
                OfflineSigningSelfServiceEnabled: true);
            using var enrolledResponse = await profile.EnrolAsync(selfEnrolment, signingPem, "Laptop",
                purpose: "offlineSigning", deviceId: device, deviceName: "Laptop", signingKey: signing);
            Assert.Equal(HttpStatusCode.Created, enrolledResponse.StatusCode);
            var enrolled = await TestJson.Read(enrolledResponse);
            Assert.Equal("offlineSigning", enrolled.GetProperty("purpose").GetString());
            var documentId = enrolled.GetProperty("documentId").GetGuid();
            Assert.Equal(1, signing.SignCalls);

            // One signature covers the typed header and the whole selected batch.
            var entries = TwoJournalEntries();
            var batch = await new OfflineBatchSigner(signing).SignAsync(Guid.NewGuid(), entries);
            Assert.Equal(2, signing.SignCalls);
            var verifyHref = root["offlineSyncVerify"];
            var verified = await TestJson.Post(rig.Member, verifyHref, BatchBody(batch));
            Assert.Equal(batch.Header.BatchId, verified.GetProperty("batchId").GetGuid());
            Assert.Equal(batch.Header.JournalId, verified.GetProperty("journalId").GetGuid());
            Assert.Equal(device, verified.GetProperty("deviceId").GetGuid());
            Assert.Equal("Laptop", verified.GetProperty("deviceName").GetString());
            Assert.Equal(batch.Header.CertificateThumbprint, verified.GetProperty("certificateThumbprint").GetString());
            Assert.Equal(2, verified.GetProperty("entryCount").GetInt32());
            Assert.Equal(batch.Header.FirstSequence, verified.GetProperty("firstSequence").GetInt64());
            Assert.Equal(batch.Header.LastSequence, verified.GetProperty("lastSequence").GetInt64());

            // Retrying the same signed batch reuses its signature: no new prompt, same answer.
            var retried = await TestJson.Post(rig.Member, verifyHref, BatchBody(batch));
            Assert.Equal(batch.Header.BatchId, retried.GetProperty("batchId").GetGuid());
            Assert.Equal(2, signing.SignCalls);

            // Any change to the signed header, the signature or the selected entries is refused.
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(verifyHref, new
                {
                    header = batch.Header with { Nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) },
                    algorithm = batch.Algorithm,
                    signature = batch.Signature,
                    entries = batch.Entries,
                }),
                HttpStatusCode.BadRequest, "OFFLINE_SIGNING_BATCH_INVALID");
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(verifyHref, new
                {
                    header = batch.Header,
                    algorithm = batch.Algorithm,
                    signature = batch.Signature,
                    entries = batch.Entries.Take(1).ToList(),
                }),
                HttpStatusCode.BadRequest, "OFFLINE_SIGNING_BATCH_INVALID");
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(verifyHref, new
                {
                    header = batch.Header,
                    algorithm = batch.Algorithm,
                    signature = Convert.ToBase64String(new byte[256]),
                    entries = batch.Entries,
                }),
                HttpStatusCode.BadRequest, "OFFLINE_SIGNING_BATCH_INVALID");

            // A batch claiming another device, or presented by somebody else, has no usable signing certificate.
            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(verifyHref, new
                {
                    header = batch.Header with { DeviceId = Guid.NewGuid() },
                    algorithm = batch.Algorithm,
                    signature = batch.Signature,
                    entries = batch.Entries,
                }),
                HttpStatusCode.Forbidden, "OFFLINE_SIGNING_CERTIFICATE_REFUSED");
            await ExpectRefusalAsync(
                await rig.Admin.PostAsJsonAsync(verifyHref, BatchBody(batch)),
                HttpStatusCode.Forbidden, "OFFLINE_SIGNING_CERTIFICATE_REFUSED");

            // Revoking the signing certificate stops verifying at once.
            var listed = (await TestJson.Get(rig.Member, root["certificates"])).EnumerateArray()
                .Single(k => k.GetProperty("documentId").GetGuid() == documentId);
            using (var revoked = await rig.Member.PostAsJsonAsync(Links(listed)["revoke"], new { reason = "replaced" }))
            {
                Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            }

            await ExpectRefusalAsync(
                await rig.Member.PostAsJsonAsync(verifyHref, BatchBody(batch)),
                HttpStatusCode.Forbidden, "OFFLINE_SIGNING_CERTIFICATE_REVOKED");
        }
        finally
        {
            Environment.SetEnvironmentVariable(LicensesVariable, null);
            Environment.SetEnvironmentVariable(VerifyKeyVariable, null);
        }
    }

    private static async Task<JsonElement> SetOfflineSigningSettingsAsync(
        HttpClient client, bool selfService, bool offlineSigning, Guid parent)
    {
        var href = Links(await TestJson.Get(client, "/api"))["certificateSettings"];
        using var read = await client.GetAsync(href);
        await TestJson.Read(read);
        using var write = await PutWithTagAsync(client, href,
            new
            {
                selfServiceEnabled = selfService,
                parentFolderId = parent,
                unattestedAllowed = true,
                offlineSigningSelfServiceEnabled = offlineSigning,
            },
            read.Headers.ETag!.Tag);
        return await TestJson.Read(write);
    }

    private static string SigningCertificate(
        string subject, string email, RSA key, X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature)
    {
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: true));
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(email);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return certificate.ExportCertificatePem();
    }

    private static X509Certificate2 Holding(string pem, RSA key)
    {
        using var offered = X509Certificate2.CreateFromPem(pem);
        using var pair = offered.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(pair.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    private static List<SyncJournalEntry> TwoJournalEntries()
    {
        var documentId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var first = SyncJournal.Next([], Guid.NewGuid(), SyncOperationKind.Rename,
            new SyncJournalTarget(DocumentId: documentId), new SyncJournalBase("\"etag\""), new RenamePayload("One"), authoredAt: now);
        var second = SyncJournal.Next([first], Guid.NewGuid(), SyncOperationKind.IndexFieldSet,
            new SyncJournalTarget(DocumentId: documentId, FieldDefinitionId: Guid.NewGuid()),
            new SyncJournalBase("\"etag\""), new IndexFieldPayload(["a", "b"]), authoredAt: now.AddSeconds(1));
        return [first, second];
    }

    private static object BatchBody(OfflineSignedBatch batch) => new
    {
        header = batch.Header,
        algorithm = batch.Algorithm,
        signature = batch.Signature,
        entries = batch.Entries,
    };

    private static async Task ExpectRefusalAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        using (response)
        {
            Assert.Equal(status, response.StatusCode);
            Assert.Contains(code, await response.Content.ReadAsStringAsync());
        }
    }

    private sealed class MemorySigningKey(X509Certificate2 certificate, Guid deviceId) : IOfflineSigningKey
    {
        public X509Certificate2 Certificate { get; } = certificate;
        public Guid DeviceId { get; } = deviceId;
        public int SignCalls { get; private set; }

        public Task<byte[]> SignAsync(OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken = default)
        {
            SignCalls++;
            return Task.FromResult(OfflineSignature.Sign(Certificate, algorithm, data));
        }
    }
}
