using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Api.OfflineArchives;
using Alcifra.Infrastructure.Persistence;
using Alcifra.SealedArchive;

namespace Alcifra.EndToEndTests;

// The SEALED offline archive (ADR 0960/0961, owner 2026-12-03): the same subtree the plain export carries, in the
// signed .alcifra container — the door the desktop's offline mode opens. Its cover verifies against the signing keys
// the root publishes, with no server in reach; the payload opens with the caller's card.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class OfflineArchiveTests
{
    private readonly E2EApiFactory _factory;

    public OfflineArchiveTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_repository_exports_as_a_signed_alcifra_that_the_published_keys_verify()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        await SetRecoveryCertificateAsync(tenantId);

        // The SEALED export runs as a PERSON: the archive seals to the exporter's own certificate, and a service
        // account holds none (ArchiveRecipientWithoutCertificateException).
        var email = $"archivist-{Guid.NewGuid():N}@e2e.local";
        await _factory.SeedUserAsync(tenantId, email, "archive-1234", "Archivist");
        await _factory.GrantTenantAdminAsync(email);
        var archivist = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "archive-1234"));

        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Sealed {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();
        var documentId = (await TestJson.Post(owner, $"/api/documents/{repoId}/children", new { name = "Road map" })).GetProperty("id").GetGuid();
        var created = await TestJson.Post(owner, $"/api/documents/{documentId}/versions", new { fileExtension = ".txt" });
        using (var storage = new HttpClient())
        {
            (await storage.PutAsync(created.GetProperty("uploadUrl").GetString()!, new ByteArrayContent(Encoding.UTF8.GetBytes($"road-map-{Guid.NewGuid():N}")))).EnsureSuccessStatusCode();
        }

        await TestJson.Put(owner, $"/api/documents/{documentId}/versions/{created.GetProperty("id").GetGuid()}", new { allowDuplicate = true });

        // Where reader certificates live and on what terms (the enrolment rig's own preparation): self-service on,
        // filed under the repository, hardware without attestation allowed — the test's key is a throwaway software one.
        var settingsHref = Links(await TestJson.Get(archivist, "/api"))["certificateSettings"];
        using (var read = await archivist.GetAsync(settingsHref))
        {
            read.EnsureSuccessStatusCode();
            using var write = new HttpRequestMessage(HttpMethod.Put, settingsHref)
            {
                Content = JsonContent.Create(new { selfServiceEnabled = true, parentFolderId = repoId, unattestedAllowed = true }),
            };
            write.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag!.Tag);
            (await archivist.SendAsync(write)).EnsureSuccessStatusCode();
        }

        // An archive seals to the exporter's OWN certificate (ARCHIVE_RECIPIENT_WITHOUT_CERTIFICATE names the fact):
        // enrol a throwaway one bound by its address, as a person's self-service enrolment does — AFTER the settings,
        // which decide where certificates are filed.
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=Archivist", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(email);
        certificateRequest.CertificateExtensions.Add(san.Build());
        using var archivistKey = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        await TestJson.Post(archivist, "/api/certificates", new { certificatePem = archivistKey.ExportCertificatePem(), label = "Archivist's key" });

        // The document advertises the sealed door beside the plain one (ADR 0543: the rel is the surface).
        var document = await TestJson.Get(archivist, $"/api/documents/{repoId}");
        Assert.Contains(document.GetProperty("links").EnumerateArray(),
            link => link.GetProperty("rel").GetString() == "offlineArchive");

        // The archive streams as .alcifra, and its cover verifies against the keys the ROOT publishes — the client's
        // offline trust path: fetch once at sign-in, verify with no server later.
        using var response = await archivist.GetAsync($"/api/documents/{repoId}/offline-archive");
        var archiveBytes = await response.Content.ReadAsByteArrayAsync();
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {Encoding.UTF8.GetString(archiveBytes)}");
        Assert.Contains(".alcifra", response.Content.Headers.ContentDisposition?.FileName ?? string.Empty);

        var published = await TestJson.Get(archivist, "/api/archive-signing-keys");
        var trusted = published.GetProperty("certificates").EnumerateArray()
            .Select(pem => X509Certificate2.CreateFromPem(pem.GetString()!))
            .ToList();
        Assert.NotEmpty(trusted);

        using var stream = new MemoryStream(archiveBytes);
        var cover = SealedArchiveReader.ReadCover(stream, trusted);
        Assert.StartsWith("Sealed ", cover.Name);
        Assert.True(cover.Source!.TenantId == tenantId, "the cover names its source tenant");
        Assert.Contains(cover.Recipients, r => r.Kind == ArchiveRecipientKind.Recovery);
    }

    [Fact]
    public async Task A_HEAD_reports_the_missing_recovery_certificate_before_any_selection_is_made()
    {
        var (clientId, secret, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: true);
        var owner = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, secret));
        var email = $"preflight-{Guid.NewGuid():N}@e2e.local";
        var userId = await _factory.SeedUserAsync(tenantId, email, "preflight-1234", "Pre Flight");
        await _factory.GrantTenantAdminAsync(email);
        var archivist = _factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, "preflight-1234"));
        var repoId = (await TestJson.Post(owner, "/api/repositories", new { name = $"Preflight {Guid.NewGuid():N}" })).GetProperty("id").GetGuid();

        await SetRecoveryCertificateAsync(tenantId, withCertificate: false);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Pre Flight", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(email);
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        await _factory.EnrolReaderCertificateAsync(tenantId, userId, certificate.ExportCertificatePem());

        using var refused = await archivist.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/documents/{repoId}/offline-archive"));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        await SetRecoveryCertificateAsync(tenantId, withCertificate: true);
        using var available = await archivist.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/api/documents/{repoId}/offline-archive"));
        Assert.Equal(HttpStatusCode.OK, available.StatusCode);
    }

    private static IReadOnlyDictionary<string, string> Links(JsonElement resource) =>
        resource.GetProperty("links").EnumerateArray()
            .GroupBy(l => l.GetProperty("rel").GetString()!)
            .ToDictionary(g => g.Key, g => g.First().GetProperty("href").GetString()!);

    // ADR 0960: no archive is made without the tenant's recovery certificate. Set as alcifra does (#1695).
    private async Task SetRecoveryCertificateAsync(Guid tenantId, bool withCertificate = true)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var tenant = await db.Tenants.SingleAsync(t => t.Id == tenantId);
        // The test's key is a throwaway SOFTWARE key: the tenant must allow hardware without attestation (ADR 0963),
        // as the owner's demo tenant does for walks.
        tenant.CertificateUnattestedAllowed = true;
        if (withCertificate)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=recovery", key, HashAlgorithmName.SHA256);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            tenant.OfflineExportRecoveryCertificatePem = certificate.ExportCertificatePem();
        }

        await db.SaveChangesAsync();
    }
}
