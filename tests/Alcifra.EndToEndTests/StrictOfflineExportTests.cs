using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using MimeKit.Cryptography;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.EndToEndTests;

// The offline export on a tenant that refuses plaintext doors (ADR 0928; #1759 slice 4): only where the Encryption
// Module allows it (the TestModule's hook, set per test), content as the envelope the reader's own key opens, and,
// when the module says so, index data and chat sealed to the reader as well. Whether a phone may hold the PIN for a
// session is the module's answer on the offline policy (ADR 0931, #1780); nothing is ever re-sealed on the device.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class StrictOfflineExportTests
{
    // Unique per test process (ADR 0884: a mutating fixture creates its own data): the tenant is a NAMED one shared
    // by every test in the leg, and byte-identical content is refused at finalize by default since ADR 1118.
    private static readonly string Marker = $"STRICT-OFFLINE-MARKER-{Guid.NewGuid():N}";
    private readonly E2EApiFactory _factory;

    public StrictOfflineExportTests(E2EApiFactory factory) => _factory = factory;

    private sealed record Reader(HttpClient Api, Guid DocumentId, byte[] Pkcs12, string Email);

    private async Task<Reader> ReaderWithADocumentAsync(string fileExtension = ".pdf", byte[]? content = null)
    {
        var tenantId = await _factory.SeedTenantNamedAsync(E2EApiFactory.StrictTenantName);
        var email = $"offline-{Guid.NewGuid():N}@e2e.local";
        var userId = await _factory.SeedUserAsync(tenantId, email, "of-1234", "Offline", canManageRepositories: true, isTenantAdmin: true);
        var (pem, pkcs12) = Certificate(email);
        await _factory.EnrolReaderCertificateAsync(tenantId, userId, pem);
        var api = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "of-1234"));

        var repository = (await TestJson.Post(api, "/api/repositories", new { name = $"repo-{Marker}-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var documentId = (await TestJson.Post(api, $"/api/documents/{repository}/children", new { name = $"doc-{Marker}-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        await UploadAsync(api, documentId, content ?? Encoding.ASCII.GetBytes($"{Marker} on the road\n"), fileExtension,
            comment: $"{Marker} comment");
        await TestJson.Post(api, $"/api/documents/{documentId}/chat", new { body = $"{Marker} in the chat" });
        var version = (await TestJson.Get(api, $"/api/documents/{documentId}/versions")).GetProperty("versions")[0].GetProperty("id").GetGuid();
        // Annotations apply only to PDF and image originals (ADR 1268): the converted kinds this helper is called
        // with (JSON, for its preview sidecar) carry none.
        if (NativeAnnotations.AppliesToExtension(fileExtension))
        {
            await TestJson.Post(api, $"/api/documents/{documentId}/versions/{version}/annotations",
                new { pageIndex = 0, kind = 0, positionX = 0.1, positionY = 0.2, text = $"{Marker} pinned", color = "#FFEB3B" });
        }
        return new Reader(api, documentId, pkcs12, email);
    }

    private static (string Pem, byte[] Pkcs12) Certificate(string email)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest($"CN={email}, E={email}", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(System.Security.Cryptography.X509Certificates.X509KeyUsageFlags.KeyEncipherment, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(email);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return (certificate.ExportCertificatePem(), certificate.Export(X509ContentType.Pkcs12));
    }

    private static async Task UploadAsync(HttpClient api, Guid documentId, byte[] plaintext, string fileExtension = ".pdf", string? comment = null)
    {
        var version = await TestJson.Post(api, $"/api/documents/{documentId}/versions", new { fileExtension });
        var body = plaintext;
        object finalize = new { allowDuplicate = true, comment };
        if (version.TryGetProperty("encryption", out var encryption) && encryption.ValueKind == JsonValueKind.Object)
        {
            var dek = RandomNumberGenerator.GetBytes(32);
            var blob = new byte[12 + plaintext.Length + 16];
            RandomNumberGenerator.Fill(blob.AsSpan(0, 12));
            using (var aes = new AesGcm(dek, 16))
            {
                aes.Encrypt(blob.AsSpan(0, 12), plaintext, blob.AsSpan(12, plaintext.Length), blob.AsSpan(^16..));
            }

            using var kek = RSA.Create();
            kek.ImportFromPem(encryption.GetProperty("publicKeyPem").GetString()!);
            body = blob;
            finalize = new
            {
                wrappedDek = Convert.ToBase64String(kek.Encrypt(dek, RSAEncryptionPadding.OaepSHA256)),
                kekGeneration = encryption.GetProperty("kekGeneration").GetString()!,
                allowDuplicate = true,
                comment,
            };
        }

        using var anonymous = new HttpClient();
        Assert.True((await anonymous.PutAsync(version.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(body))).IsSuccessStatusCode);
        var self = version.GetProperty("links").EnumerateArray().First(l => l.GetProperty("rel").GetString() == "self").GetProperty("href").GetString()!;
        await TestJson.Put(api, self, finalize);
    }

    private static async Task<byte[]> OpenAsync(byte[] smime, byte[] pkcs12)
    {
        var message = await MimeMessage.LoadAsync(new MemoryStream(smime));
        using var context = new TemporarySecureMimeContext();
        await context.ImportAsync(new MemoryStream(pkcs12), string.Empty);
        var part = Assert.IsAssignableFrom<MimePart>(Assert.IsAssignableFrom<ApplicationPkcs7Mime>(message.Body).Decrypt(context));
        using var opened = new MemoryStream();
        await part.Content!.DecodeToAsync(opened);
        return opened.ToArray();
    }

    private async Task<HttpResponseMessage> ExportAsync(Reader reader, string? policy)
    {
        var previous = Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_OFFLINE");
        Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_OFFLINE", policy);
        try
        {
            var href = (await TestJson.Get(reader.Api, $"/api/documents/{reader.DocumentId}")).GetProperty("links").EnumerateArray()
                .Single(l => l.GetProperty("rel").GetString() == "offlineExport").GetProperty("href").GetString()!;
            var response = await reader.Api.GetAsync(href);
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
        finally
        {
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_OFFLINE", previous);
        }
    }

    private static string Text(ZipArchive zip, string path)
    {
        using var reader = new StreamReader(zip.GetEntry(path)!.Open());
        return reader.ReadToEnd();
    }

    private static byte[] Bytes(ZipArchive zip, string path)
    {
        using var stream = new MemoryStream();
        zip.GetEntry(path)!.Open().CopyTo(stream);
        return stream.ToArray();
    }

    [Fact]
    public async Task Without_the_modules_permission_a_strict_tenant_refuses_the_offline_export()
    {
        var reader = await ReaderWithADocumentAsync();

        var refused = await ExportAsync(reader, policy: null);

        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("OFFLINE_EXPORT_NOT_ALLOWED_ON_THIS_TENANT", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task On_a_strict_tenant_each_preview_page_travels_enveloped_to_the_reader()
    {
        // #2785 (ADR 1205): a converted kind's preview sidecar is rendered at export and enveloped page by page to the
        // caller's certificates, exactly as the content is — no plaintext rendering leaves the server.
        var reader = await ReaderWithADocumentAsync(".json", Encoding.UTF8.GetBytes($"{{\"marker\":\"{Marker} preview\",\"value\":42}}"));

        using var response = await ExportAsync(reader, "allow");
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

        var preview = JsonDocument.Parse(Text(zip, "tree/previews.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Single()).RootElement;
        Assert.Equal(0, preview.GetProperty("page").GetInt32());
        Assert.Equal("application/pkcs7-mime", preview.GetProperty("contentType").GetString());
        Assert.Equal(".json", preview.GetProperty("fileExtension").GetString());
        var envelope = Bytes(zip, $"blobs/{preview.GetProperty("blobRef").GetString()}");
        Assert.DoesNotContain(Marker, Encoding.ASCII.GetString(envelope), StringComparison.Ordinal);
        var opened = Encoding.UTF8.GetString(await OpenAsync(envelope, reader.Pkcs12));
        Assert.Contains($"{Marker} preview", opened, StringComparison.Ordinal);
        Assert.Contains("\n", opened, StringComparison.Ordinal);   // the pretty-printed rendition, not the raw bytes
    }

    [Fact]
    public async Task On_a_strict_tenant_content_and_the_sealed_part_travel_sealed_even_when_the_module_only_allows()
    {
        // #2785 decision 1 (ADR 1211): the door posture decides the sealed part, not the module's extra opt-in.
        var reader = await ReaderWithADocumentAsync();

        using var response = await ExportAsync(reader, "allow");
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

        var version = JsonDocument.Parse(Text(zip, "tree/versions.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Single()).RootElement;
        Assert.Equal("application/pkcs7-mime", version.GetProperty("contentType").GetString());
        var envelope = Bytes(zip, $"blobs/{version.GetProperty("blobRef").GetString()}");
        Assert.DoesNotContain(Marker, Encoding.ASCII.GetString(envelope), StringComparison.Ordinal);   // nothing readable on the way out
        Assert.Equal($"{Marker} on the road\n", Encoding.ASCII.GetString(await OpenAsync(envelope, reader.Pkcs12)));
        Assert.Null(zip.GetEntry("tree/chat.jsonl"));
        Assert.Null(zip.GetEntry("tree/index-data.jsonl"));
        Assert.Null(zip.GetEntry("tree/annotations.jsonl"));
        Assert.Null(zip.GetEntry("sync/tags.jsonl"));
        Assert.Null(zip.GetEntry("sync/capabilities.jsonl"));
        Assert.NotNull(zip.GetEntry("sync/source.json"));
        Assert.NotNull(zip.GetEntry("sync/journal.jsonl"));
        var sealedPart = Bytes(zip, "tree/sealed.p7m");
        Assert.DoesNotContain(Marker, Encoding.ASCII.GetString(sealedPart), StringComparison.Ordinal);
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(await OpenAsync(sealedPart, reader.Pkcs12))!;
        Assert.Contains(Marker, files["tree/chat.jsonl"], StringComparison.Ordinal);
        Assert.Contains(Marker, files["tree/annotations.jsonl"], StringComparison.Ordinal);
        Assert.True(files.ContainsKey("tree/index-data.jsonl"));
        Assert.Contains(reader.DocumentId.ToString(), files["sync/tags.jsonl"], StringComparison.Ordinal);
        Assert.Contains(reader.DocumentId.ToString(), files["sync/capabilities.jsonl"], StringComparison.Ordinal);
        Assert.True(JsonDocument.Parse(Text(zip, "manifest.json")).RootElement.GetProperty("sealedIndexDataChatAndAnnotations").GetBoolean());
    }

    [Fact]
    public async Task Where_the_module_seals_them_index_data_chat_and_annotations_travel_sealed_to_the_reader()
    {
        var reader = await ReaderWithADocumentAsync();

        using var response = await ExportAsync(reader, "seal");
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

        Assert.Null(zip.GetEntry("tree/chat.jsonl"));
        Assert.Null(zip.GetEntry("tree/index-data.jsonl"));
        Assert.Null(zip.GetEntry("tree/annotations.jsonl"));   // #2785: the pinned text is as much content as the thread
        var sealedPart = Bytes(zip, "tree/sealed.p7m");
        Assert.DoesNotContain(Marker, Encoding.ASCII.GetString(sealedPart), StringComparison.Ordinal);
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(await OpenAsync(sealedPart, reader.Pkcs12))!;
        Assert.Contains(Marker, files["tree/chat.jsonl"], StringComparison.Ordinal);
        Assert.Contains(Marker, files["tree/annotations.jsonl"], StringComparison.Ordinal);
        Assert.True(files.ContainsKey("tree/index-data.jsonl"));
        Assert.True(JsonDocument.Parse(Text(zip, "manifest.json")).RootElement.GetProperty("sealedIndexDataChatAndAnnotations").GetBoolean());

        // The content-naming metadata travels in the sealed part (#2785, ADR 1215): the plaintext files keep only
        // structural fields, and the sealed files are the full originals the merger reads once opened.
        Assert.DoesNotContain(Marker, Text(zip, "tree/documents.jsonl"), StringComparison.Ordinal);
        Assert.Contains("\"name\":\"\"", Text(zip, "tree/documents.jsonl"));
        Assert.DoesNotContain(Marker, Text(zip, "tree/versions.jsonl"), StringComparison.Ordinal);
        Assert.Contains("\"comment\":null", Text(zip, "tree/versions.jsonl"));
        Assert.DoesNotContain(Marker, Text(zip, "manifest.json"), StringComparison.Ordinal);
        Assert.DoesNotContain(reader.Email, Text(zip, "principals/principals.json"), StringComparison.Ordinal);
        Assert.DoesNotContain("Offline", Text(zip, "principals/principals.json"), StringComparison.Ordinal);
        Assert.Contains("\"name\":\"\"", Text(zip, "masks/masks.json"));
        Assert.Contains(Marker, files["tree/documents.jsonl"], StringComparison.Ordinal);
        Assert.Contains(Marker, files["tree/versions.jsonl"], StringComparison.Ordinal);
        Assert.Contains(Marker, files["manifest.json"], StringComparison.Ordinal);
        Assert.Contains(reader.Email, files["principals/principals.json"], StringComparison.Ordinal);
        Assert.True(files.ContainsKey("masks/masks.json"));
        Assert.True(files.ContainsKey("labels/labels.json"));
    }

    [Fact]
    public async Task On_a_tenant_without_plaintext_refusal_the_module_may_still_seal_the_exported_index_and_chat()
    {
        // #2785 decision 1 (ADR 1211): the module's SealIndexDataAndChat may opt a non-strict tenant in.
        var rig = await TestModuleRig.CreateAsync(_factory);
        using var vendorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var (pem, pkcs12) = Certificate(rig.AdminEmail);
        var previousVerify = Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY");
        var previousEnrolment = Environment.GetEnvironmentVariable("ALCIFRA_TESTMODULE_LICENSES_ENROLMENT");
        try
        {
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY", vendorKey.ExportSubjectPublicKeyInfoPem());
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_LICENSES_ENROLMENT", "1");
            await TestModuleRig.ActivateAsync(rig, vendorKey);
            Guid adminId;
            using (var scope = _factory.Services.CreateScope())
            {
                adminId = await scope.ServiceProvider.GetRequiredService<AlcifraDbContext>().Users
                    .IgnoreQueryFilters(["TenantFilter"])
                    .Where(u => u.Email == rig.AdminEmail).Select(u => u.Id).SingleAsync();
            }

            await _factory.EnrolReaderCertificateAsync(rig.TenantId, adminId, pem);
            var documentId = (await TestJson.Post(rig.Admin, $"/api/documents/{rig.RepoId}/children",
                new { name = $"doc-{Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
            await UploadAsync(rig.Admin, documentId, Encoding.ASCII.GetBytes($"{Marker} on the road\n"));
            await TestJson.Post(rig.Admin, $"/api/documents/{documentId}/chat", new { body = $"{Marker} in the chat" });

            using var response = await ExportAsync(new Reader(rig.Admin, documentId, pkcs12, rig.AdminEmail), "seal");
            response.EnsureSuccessStatusCode();
            using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

            Assert.Null(zip.GetEntry("tree/chat.jsonl"));
            Assert.Null(zip.GetEntry("tree/index-data.jsonl"));
            var sealedPart = Bytes(zip, "tree/sealed.p7m");
            Assert.DoesNotContain(Marker, Encoding.ASCII.GetString(sealedPart), StringComparison.Ordinal);
            var files = JsonSerializer.Deserialize<Dictionary<string, string>>(await OpenAsync(sealedPart, pkcs12))!;
            Assert.Contains(Marker, files["tree/chat.jsonl"], StringComparison.Ordinal);
            Assert.True(files.ContainsKey("tree/index-data.jsonl"));
            var version = JsonDocument.Parse(Text(zip, "tree/versions.jsonl").Split('\n', StringSplitOptions.RemoveEmptyEntries).Single()).RootElement;
            Assert.NotEqual("application/pkcs7-mime", version.GetProperty("contentType").GetString());   // content stays plain on this posture
        }
        finally
        {
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_VERIFY_KEY", previousVerify);
            Environment.SetEnvironmentVariable("ALCIFRA_TESTMODULE_LICENSES_ENROLMENT", previousEnrolment);
            rig.Admin.Dispose();
            rig.Owner.Dispose();
        }
    }

    [Fact]
    public async Task The_phone_learns_from_the_offline_policy_whether_it_may_hold_the_PIN_for_a_session()
    {
        // ADR 1160: the TENANT's own setting travels on the policy every phone reads — with no module deciding it any
        // more (the TestModule's offline hook no longer answers this, which is the point) — and nothing in the export
        // invites the device to re-seal anything.
        var reader = await ReaderWithADocumentAsync();
        Assert.False(await PinOncePerSessionAsync(reader));               // the default: a PIN for every decryption
        try
        {
            await SetPinOncePerSessionAsync(reader, value: true);         // the tenant administrator flips it
            Assert.True(await PinOncePerSessionAsync(reader));
        }
        finally
        {
            // The Strict tenant is SHARED by this leg's tests (ADR 0884): what this test flips, it flips back.
            await SetPinOncePerSessionAsync(reader, value: false);
        }

        using var response = await ExportAsync(reader, "session");
        response.EnsureSuccessStatusCode();
        using var zip = new ZipArchive(new MemoryStream(await response.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        Assert.False(JsonDocument.Parse(Text(zip, "manifest.json")).RootElement.TryGetProperty("contentResealableOnDevice", out _));
    }

    private static async Task<bool> PinOncePerSessionAsync(Reader reader) =>
        (await TestJson.Get(reader.Api, await PolicyHrefAsync(reader))).GetProperty("pinOncePerSession").GetBoolean();

    // The resource is PUT-only (ADR 0872): the whole policy goes back, the tag from the read it filled (ADR 0794).
    private static async Task SetPinOncePerSessionAsync(Reader reader, bool value)
    {
        var href = await PolicyHrefAsync(reader);
        using var read = await reader.Api.GetAsync(href);
        var policy = await read.Content.ReadFromJsonAsync<JsonElement>();
        var body = new
        {
            allowed = policy.GetProperty("allowed").GetBoolean(),
            notifications = policy.GetProperty("notifications").GetBoolean(),
            openedDocuments = policy.GetProperty("openedDocuments").GetBoolean(),
            chosenFolders = policy.GetProperty("chosenFolders").GetBoolean(),
            unlockMode = policy.GetProperty("unlockMode").GetString(),
            refreshMode = policy.GetProperty("refreshMode").GetString(),
            maxUnlockedMinutes = policy.GetProperty("maxUnlockedMinutes").GetInt32(),
            pinOncePerSession = value,
        };

        using var request = new HttpRequestMessage(HttpMethod.Put, href) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag?.Tag);
        using var saved = await reader.Api.SendAsync(request);
        await TestJson.Read(saved);
    }

    // Followed from /me (ADR 0543).
    private static async Task<string> PolicyHrefAsync(Reader reader) =>
        (await TestJson.Get(reader.Api, "/api/me")).GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == "offlineCachePolicy").GetProperty("href").GetString()!;
}
