using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Domain.ServiceAccounts;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.EndToEndTests;

// Source-exporter identities (ADR 1231, slice 1): an administrator registers a signing-only public certificate
// against an active service account with CanImport, reads it with its ETag, and revokes it under If-Match.
// The registration is deliberately not a reader certificate — it has its own table and its own policy.
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class SourceExporterTests
{
    private readonly E2EApiFactory _factory;

    public SourceExporterTests(E2EApiFactory factory) => _factory = factory;

    [Fact]
    public async Task A_registered_exporter_is_listed_readable_with_an_ETag_and_revocable_under_If_Match()
    {
        var (client, tenantId) = await ManagerAsync(canImport: true);
        using var _c = client;
        var serviceAccountId = await SeedServiceAccountAsync(tenantId, canImport: true, canManageServiceAccounts: true, name: "archive-sync");
        var pem = CertificatePem("Archive migration");

        // Follow the root to the collection and the collection's register rel.
        var root = await TestJson.Get(client, "/api");
        var sourceExportersHref = LinkOf(root, "sourceExporters");
        var emptyListing = await TestJson.Get(client, sourceExportersHref);
        var registerHref = LinkOf(emptyListing, "register");

        using var createdResponse = await client.PostAsJsonAsync(registerHref, new
        {
            name = "  Archive migration  ",
            sourceSystem = " ARCHIVE ",
            serviceAccountId,
            certificatePem = pem,
        });
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await TestJson.Read(createdResponse);
        var id = created.GetProperty("id").GetGuid();

        using var certificate = X509Certificate2.CreateFromPem(pem);
        var expectedThumbprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        Assert.Equal("Archive migration", created.GetProperty("name").GetString());
        Assert.Equal("archive", created.GetProperty("sourceSystem").GetString());
        Assert.Equal(serviceAccountId, created.GetProperty("serviceAccountId").GetGuid());
        Assert.Equal("archive-sync", created.GetProperty("serviceAccountName").GetString());
        Assert.Equal(expectedThumbprint, created.GetProperty("certificateThumbprint").GetString());
        Assert.Equal(certificate.SerialNumber.ToUpperInvariant(), created.GetProperty("certificateSerial").GetString());
        Assert.True(created.GetProperty("canRevoke").GetBoolean());
        Assert.Contains(created.GetProperty("links").EnumerateArray(), l => l.GetProperty("rel").GetString() == "revoke");
        var etag = createdResponse.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrWhiteSpace(etag));

        // The collection lists the row and advertises how to register; the row advertises its self and revoke rels.
        var listing = await TestJson.Get(client, sourceExportersHref);
        var row = listing.GetProperty("sourceExporters").EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == id);
        Assert.Contains(listing.GetProperty("links").EnumerateArray(), l => l.GetProperty("rel").GetString() == "register");
        var selfHref = LinkOf(row, "self");
        var revokeHref = LinkOf(row, "revoke");

        // GET and its HEAD companion both answer with the token.
        using var getResponse = await client.GetAsync(selfHref);
        var fetched = await TestJson.Read(getResponse);
        Assert.Equal("archive", fetched.GetProperty("sourceSystem").GetString());
        Assert.Equal(etag, getResponse.Headers.ETag?.Tag);
        using var headRequest = new HttpRequestMessage(HttpMethod.Head, selfHref);
        using var headResponse = await client.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.NoContent, headResponse.StatusCode);
        Assert.Equal(etag, headResponse.Headers.ETag?.Tag);

        // Revocation requires the tag the caller read.
        var missingTag = await RevokeAsync(client, revokeHref, etag: null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missingTag.StatusCode);
        Assert.Equal("IF_MATCH_REQUIRED", await ErrorCodeAsync(missingTag));

        var staleTag = await RevokeAsync(client, revokeHref, etag: $"\"{Guid.NewGuid()}\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleTag.StatusCode);
        Assert.Equal("ETAG_MISMATCH", await ErrorCodeAsync(staleTag));

        using var revokedResponse = await RevokeAsync(client, revokeHref, etag, new { reason = "retired" });
        Assert.Equal(HttpStatusCode.OK, revokedResponse.StatusCode);
        var revoked = await TestJson.Read(revokedResponse);
        Assert.False(revoked.GetProperty("canRevoke").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, revoked.GetProperty("revokedAt").ValueKind);
        Assert.Equal("retired", revoked.GetProperty("revocationReason").GetString());
        Assert.DoesNotContain(revoked.GetProperty("links").EnumerateArray(), l => l.GetProperty("rel").GetString() == "revoke");
        Assert.NotEqual(etag, revokedResponse.Headers.ETag?.Tag);

        // Revocation is one-way.
        using var again = await RevokeAsync(client, revokeHref, revokedResponse.Headers.ETag!.Tag);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_ALREADY_REVOKED", await ErrorCodeAsync(again));

        // Audit names the source system and the exporter, in both directions.
        var registered = await TestJson.Get(client, "/api/audit-events?action=SourceExporter.Registered");
        Assert.Contains(registered.GetProperty("events").EnumerateArray(), e =>
            e.GetProperty("targetId").GetGuid() == id
            && e.GetProperty("targetName").GetString() == "Archive migration"
            && e.GetProperty("details").GetString()!.Contains("Source system archive", StringComparison.Ordinal));
        var revokedEvents = await TestJson.Get(client, "/api/audit-events?action=SourceExporter.Revoked");
        Assert.Contains(revokedEvents.GetProperty("events").EnumerateArray(), e =>
            e.GetProperty("targetId").GetGuid() == id
            && e.GetProperty("details").GetString()!.Contains("retired", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Registration_refuses_a_private_key_a_CA_and_an_envelope_certificate()
    {
        var (client, tenantId) = await ManagerAsync();
        using var _c = client;
        var serviceAccountId = await SeedServiceAccountAsync(tenantId, canImport: true);

        using var privateKey = RSA.Create(2048);
        var leaky = CertificatePem("Leaky") + privateKey.ExportPkcs8PrivateKeyPem();
        await AssertRefusedAsync(client, serviceAccountId, leaky, "PRIVATE KEY");

        await AssertRefusedAsync(client, serviceAccountId, CertificatePem("Issuing CA", ca: true), "end-entity");
        await AssertRefusedAsync(client, serviceAccountId,
            CertificatePem("Dual", X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement), "separate key");
        await AssertRefusedAsync(client, serviceAccountId,
            CertificatePem("Expired", notBefore: DateTimeOffset.UtcNow.AddYears(-2), notAfter: DateTimeOffset.UtcNow.AddDays(-1)),
            "expired");
    }

    [Fact]
    public async Task Registration_refuses_a_service_account_that_cannot_import_is_inactive_or_missing()
    {
        var (client, tenantId) = await ManagerAsync();
        using var _c = client;

        var noImport = await SeedServiceAccountAsync(tenantId, canImport: false, name: "no-import");
        using var refusedImport = await RegisterAsync(client, noImport, CertificatePem("No import"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refusedImport.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_SERVICE_ACCOUNT_REFUSED", await ErrorCodeAsync(refusedImport));
        Assert.Contains("CanImport", await refusedImport.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var inactive = await SeedServiceAccountAsync(tenantId, canImport: true, isActive: false, name: "inactive");
        var refusedInactive = await RegisterAsync(client, inactive, CertificatePem("Inactive"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refusedInactive.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_SERVICE_ACCOUNT_REFUSED", await ErrorCodeAsync(refusedInactive));

        var refusedMissing = await RegisterAsync(client, Guid.NewGuid(), CertificatePem("Missing"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refusedMissing.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_SERVICE_ACCOUNT_REFUSED", await ErrorCodeAsync(refusedMissing));
    }

    [Fact]
    public async Task Registration_refuses_a_duplicate_thumbprint_and_invalid_name_or_source_system()
    {
        var (client, tenantId) = await ManagerAsync();
        using var _c = client;
        var serviceAccountId = await SeedServiceAccountAsync(tenantId, canImport: true);
        var pem = CertificatePem("Once");

        using var first = await RegisterAsync(client, serviceAccountId, pem);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        using var second = await RegisterAsync(client, serviceAccountId, pem, name: "Second name");
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_ALREADY_REGISTERED", await ErrorCodeAsync(second));

        using var blankName = await RegisterAsync(client, serviceAccountId, CertificatePem("Blank"), name: "   ");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blankName.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_NAME_INVALID", await ErrorCodeAsync(blankName));

        using var badSystem = await RegisterAsync(client, serviceAccountId, CertificatePem("Bad system"), sourceSystem: "bad system!");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badSystem.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_SOURCE_SYSTEM_INVALID", await ErrorCodeAsync(badSystem));
    }

    [Fact]
    public async Task A_caller_without_CanManageServiceAccounts_is_refused_and_a_service_account_with_it_may_register()
    {
        var (denied, deniedTenant) = await ManagerAsync(canManageServiceAccounts: false);
        using var _denied = denied;
        using var refused = await denied.GetAsync("/api/source-exporters");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_ADMINISTRATION_REFUSED", await ErrorCodeAsync(refused));

        var (manager, tenantId) = await ManagerAsync(canImport: true);
        using var _manager = manager;
        var target = await SeedServiceAccountAsync(tenantId, canImport: true);
        using var createdResponse = await manager.PostAsJsonAsync("/api/service-accounts", new
        {
            name = "exporter-admin",
            canManageServiceAccounts = true,
            canImport = true,
        });
        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await TestJson.Read(createdResponse);
        var clientId = created.GetProperty("clientId").GetString()!;
        var clientSecret = created.GetProperty("clientSecret").GetString()!;
        using var asServiceAccount = _factory.CreateAuthedClient(await _factory.GetTokenAsync(clientId, clientSecret));

        using var register = await RegisterAsync(asServiceAccount, target, CertificatePem("By service account"));
        Assert.Equal(HttpStatusCode.Created, register.StatusCode);
    }

    private async Task<(HttpClient Client, Guid TenantId)> ManagerAsync(
        bool canManageServiceAccounts = true, bool canViewAuditLog = true, bool canImport = false)
    {
        var (_, _, tenantId) = await _factory.SeedServiceAccountAsync(canManageRepositories: false);
        var email = $"exporter-admin-{Guid.NewGuid():N}@example.test";
        const string password = "Exporter-1234!";
        await _factory.SeedUserAsync(
            tenantId, email, password, "Exporter Admin",
            canViewAuditLog: canViewAuditLog, canManageServiceAccounts: canManageServiceAccounts, canImport: canImport);
        return (_factory.CreateAuthedClient(await _factory.GetUserTokenAsync(email, password)), tenantId);
    }

    private async Task<Guid> SeedServiceAccountAsync(
        Guid tenantId, bool canImport, bool canManageServiceAccounts = false, bool isActive = true, string? name = null)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
        var id = Guid.NewGuid();
        db.ServiceAccounts.Add(new ServiceAccount
        {
            Id = id,
            TenantId = tenantId,
            Name = name ?? $"sync-{id:N}",
            OpenIddictApplicationClientId = Guid.NewGuid().ToString(),
            IsActive = isActive,
            CanImport = canImport,
            CanManageServiceAccounts = canManageServiceAccounts,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static string CertificatePem(
        string subject,
        X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature,
        bool ca = false,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={subject}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(usage, critical: false));
        if (ca)
        {
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: true));
        }

        using var certificate = request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddDays(-1), notAfter ?? DateTimeOffset.UtcNow.AddYears(1));
        return certificate.ExportCertificatePem();
    }

    private static async Task<HttpResponseMessage> RegisterAsync(
        HttpClient client, Guid serviceAccountId, string certificatePem, string name = "Exporter", string sourceSystem = "archive") =>
        await client.PostAsJsonAsync("/api/source-exporters", new { name, sourceSystem, serviceAccountId, certificatePem });

    private static string LinkOf(JsonElement resource, string rel) =>
        resource.GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == rel)
            .GetProperty("href").GetString()!;

    private static async Task<HttpResponseMessage> RevokeAsync(
        HttpClient client, string href, string? etag, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, href)
        {
            Content = JsonContent.Create(body ?? new { reason = "retired" }),
        };
        if (etag is not null)
        {
            request.Headers.TryAddWithoutValidation("If-Match", etag);
        }

        return await client.SendAsync(request);
    }

    private static async Task AssertRefusedAsync(
        HttpClient client, Guid serviceAccountId, string pem, string expectedDetail)
    {
        using var response = await RegisterAsync(client, serviceAccountId, pem);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("SOURCE_EXPORTER_CERTIFICATE_REFUSED", await ErrorCodeAsync(response));
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains(expectedDetail, body, StringComparison.Ordinal);
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<JsonElement>(body).TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }
}
