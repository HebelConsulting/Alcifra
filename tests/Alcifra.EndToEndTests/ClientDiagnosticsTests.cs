using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Alcifra.Domain.Diagnostics;
using Alcifra.Infrastructure.Persistence;
using Alcifra.Presentation;

namespace Alcifra.EndToEndTests;

/// <summary>
/// Client diagnostics through the real doors (#2684, ADR 1146): whoami advertises nothing while Off, the administrator
/// raises the level, a client's whoami records its build and OS, the upload takes what the level asks for and drops the
/// rest, and the stored listing relates every row to its install. The per-user override and the forced flag decide one
/// person; an override of Off closes the door for them alone.
/// </summary>
[Collection(E2ECollection.Name)]
[Trait("Area", "e2e-1")]
public class ClientDiagnosticsTests(E2EApiFactory factory)
{
    private static readonly Guid Instance = Guid.Parse("A1B2C3D4-1111-2222-3333-444455556666");

    // The whole life of the switch, in order: off → information → per-user override off.
    [Fact]
    public async Task The_switch_turns_the_rel_on_presence_and_uploads_flow_and_an_override_off_closes_one_user_door()
    {
        var (_, _, tenantId) = await factory.SeedServiceAccountAsync(canManageRepositories: true);
        var adminEmail = $"diag-admin-{Guid.NewGuid():N}@e2e.local";
        const string adminPassword = "diag12345";
        await factory.SeedUserAsync(tenantId, adminEmail, adminPassword, "Diag Admin");
        await factory.GrantTenantAdminAsync(adminEmail);
        using var admin = factory.CreateAuthedClient(await factory.GetUserTokenAsync(adminEmail, adminPassword));

        var memberEmail = $"diag-member-{Guid.NewGuid():N}@e2e.local";
        const string memberPassword = "diag67890";
        var memberId = await factory.SeedUserAsync(tenantId, memberEmail, memberPassword, "Diag Member");
        using var member = factory.CreateAuthedClient(await factory.GetUserTokenAsync(memberEmail, memberPassword));

        // Off (the E2E installation sets no default level): whoami advertises NO collection rel, but the administrator
        // still sees the policy door.
        var meOff = await TestJson.Get(admin, "/api/diagnostics/whoami");
        Assert.Null(Href(meOff, WireNames.ClientDiagnosticsRel));
        var policyHref = Assert.IsType<string>(Href(meOff, "client-diagnostics-policy"));

        // The policy reads at 0 and an administrator raises it to Information, under its ETag.
        var policy = await admin.GetAsync(policyHref);
        Assert.Equal(HttpStatusCode.OK, policy.StatusCode);
        var etag = policy.Headers.ETag!.Tag;
        var raised = await admin.PutAsJsonAsync(policyHref, new { level = (int)ClientDiagnosticLevel.Information });
        Assert.Equal(HttpStatusCode.OK, raised.StatusCode);
        var noPrematch = new HttpRequestMessage(HttpMethod.Put, policyHref) { Content = JsonContent.Create(new { level = 3 }) };
        noPrematch.Headers.TryAddWithoutValidation("If-Match", "\"00000000-0000-0000-0000-000000000001\"");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await admin.SendAsync(noPrematch)).StatusCode);

        // The member's whoami now advertises the rel, and — the same call — records the install's build and OS.
        var meOn = await WithClientHeaders(member, "mobile", "0.34.10", "iOS 27.0.1").GetAsync("/api/diagnostics/whoami");
        Assert.Equal(HttpStatusCode.OK, meOn.StatusCode);
        var meOnBody = await meOn.Content.ReadFromJsonAsync<JsonElement>();
        var infoHref = Assert.IsType<string>(Href(meOnBody, WireNames.ClientDiagnosticsRel));
        using (var scope = factory.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentTenantAccessor>().TenantId = tenantId;
            var db = scope.ServiceProvider.GetRequiredService<AlcifraDbContext>();
            var instance = await db.ClientInstances.SingleAsync(i => i.UserId == memberId && i.InstanceId == Instance);
            Assert.Equal("mobile", instance.ClientKind);
            Assert.Equal("0.34.10", instance.ClientVersion);
            Assert.Equal("iOS 27.0.1", instance.OperatingSystem);
        }

        var info = await TestJson.Get(member, infoHref);
        Assert.Equal((int)ClientDiagnosticLevel.Information, info.GetProperty("level").GetInt32());
        Assert.True(info.GetProperty("maySilence").GetBoolean());
        Assert.Equal(ClientDiagnosticsLimits.MaxEntriesPerRequest, info.GetProperty("maxEntriesPerRequest").GetInt32());
        var uploadHref = Assert.IsType<string>(Href(info, "entries"));

        // A batch with one below the level (dropped), one at it and one error (kept) — sent gzipped, which the door
        // accepts as the published clients send it.
        var batch = new
        {
            entries = new object[]
            {
                Entry(ClientDiagnosticLevel.Debug, "http", "a debug line"),
                Entry(ClientDiagnosticLevel.Information, "Messenger", "opened a conversation"),
                Entry(ClientDiagnosticLevel.Error, "Messenger", "Index was outside the bounds of the array.", exception: "System.IndexOutOfRangeException"),
            },
        };
        using var gzip = new HttpClient();
        var upload = await member.PostAsync(uploadHref, Gzipped(batch));
        Assert.Equal(HttpStatusCode.OK, upload.StatusCode);
        var result = await upload.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, result.GetProperty("accepted").GetInt32());
        Assert.Equal(1, result.GetProperty("dropped").GetInt32());

        // The administrator reads what arrived, related to the install that sent it.
        var storedHref = Assert.IsType<string>(Href(await TestJson.Get(admin, policyHref), "stored"));
        var stored = await TestJson.Get(admin, storedHref);
        var rows = stored.GetProperty("entries").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        var newest = rows[0];
        Assert.Equal("Index was outside the bounds of the array.", newest.GetProperty("message").GetString());
        Assert.Equal("Error", newest.GetProperty("levelName").GetString());
        Assert.Equal("iOS 27.0.1", newest.GetProperty("operatingSystem").GetString());
        Assert.Equal("Diag Member", newest.GetProperty("userName").GetString());

        // The override: Off for THIS user closes their door alone — no rel, and an upload is refused by name.
        var userPolicyHref = $"/api/client-diagnostics/users/{memberId}";
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync(userPolicyHref,
            new { levelOverride = (int)ClientDiagnosticLevel.Off, forced = true })).StatusCode);
        var meClosed = await TestJson.Get(member, "/api/diagnostics/whoami");
        Assert.Null(Href(meClosed, WireNames.ClientDiagnosticsRel));
        var refused = await member.PostAsync(uploadHref, Gzipped(batch));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("CLIENT_DIAGNOSTICS_NOT_ENABLED", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The administrator's door stays closed to a non-administrator.
        var otherEmail = $"diag-other-{Guid.NewGuid():N}@e2e.local";
        await factory.SeedUserAsync(tenantId, otherEmail, "diag00000", "Diag Other");
        using var other = factory.CreateAuthedClient(await factory.GetUserTokenAsync(otherEmail, "diag00000"));
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync(policyHref)).StatusCode);
    }

    private static object Entry(ClientDiagnosticLevel level, string category, string message, string? exception = null) => new
    {
        clientTimestamp = DateTimeOffset.UtcNow,
        level = (int)level,
        category,
        message,
        exception,
        clientKind = "mobile",
        clientVersion = "0.34.10",
        instanceId = Instance,
    };

    private static HttpClient WithClientHeaders(HttpClient client, string kind, string version, string os)
    {
        client.DefaultRequestHeaders.Add(WireNames.ClientKindHeader, kind);
        client.DefaultRequestHeaders.Add(WireNames.ClientVersionHeader, version);
        client.DefaultRequestHeaders.Add(WireNames.ClientOperatingSystemHeader, os);
        client.DefaultRequestHeaders.Add(WireNames.ClientInstanceHeader, Instance.ToString());
        return client;
    }

    private static ByteArrayContent Gzipped(object body)
    {
        using var buffer = new MemoryStream();
        using (var gzip = new GZipStream(buffer, CompressionMode.Compress, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body)));
        }

        var content = new ByteArrayContent(buffer.ToArray());
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private static string? Href(JsonElement resource, string rel)
    {
        if (!resource.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var link in links.EnumerateArray())
        {
            if (link.TryGetProperty("rel", out var r) && r.GetString() == rel)
            {
                return link.GetProperty("href").GetString();
            }
        }

        return null;
    }
}
