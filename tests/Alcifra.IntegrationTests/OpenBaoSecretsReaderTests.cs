using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.Api.Configuration;
using Alcifra.Auth;

namespace Alcifra.IntegrationTests;

// Verifies OpenBaoSecretsReader's HTTP flow + mapping (ADR "Secrets management with OpenBao") against a fake
// OpenBao — AppRole login, KV v2 reads, and a dynamic Postgres credential composed into the connection string.
// The real OpenBao integration (a live container, AppRole + database engine) is covered by OpenBaoSecretsTests
// in the E2E project.
public class OpenBaoSecretsReaderTests
{
    private sealed class FakeOpenBaoHandler : HttpMessageHandler
    {
        public string? SentRoleId { get; private set; }
        public string? SentSecretId { get; private set; }
        public string? SentToken { get; private set; }
        public bool IncludeOwner { get; init; } = true;
        public bool IncludeRuntime { get; init; }
        public bool IncludeWebPush { get; init; }
        public bool IncludeArchiveSigning { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Headers.TryGetValues("X-Vault-Token", out var tokens))
            {
                SentToken = tokens.First();
            }

            string body;
            if (path.EndsWith("/v1/auth/approle/login"))
            {
                var login = await request.Content!.ReadAsStringAsync(cancellationToken);
                using var doc = System.Text.Json.JsonDocument.Parse(login);
                SentRoleId = doc.RootElement.GetProperty("role_id").GetString();
                SentSecretId = doc.RootElement.GetProperty("secret_id").GetString();
                body = """{"auth":{"client_token":"test-token"}}""";
            }
            else if (path.EndsWith("/v1/secret/data/alcifra/objectstorage"))
            {
                body = """{"data":{"data":{"accessKey":"AK123","secretKey":"SK456"}}}""";
            }
            else if (path.EndsWith("/v1/secret/data/alcifra/smtp"))
            {
                body = """{"data":{"data":{"user":"smtp-user","password":"smtp-pass"}}}""";
            }
            else if (path.EndsWith("/v1/secret/data/alcifra/bootstrap"))
            {
                body = """{"data":{"data":{"clientSecret":"boot-secret"}}}""";
            }
            else if (path.EndsWith("/v1/database/creds/alcifra"))
            {
                body = """{"data":{"username":"v-role-abc","password":"dyn-pass-xyz"}}""";
            }
            else if (IncludeOwner && path.EndsWith("/v1/database/static-creds/alcifra-owner"))
            {
                body = """{"data":{"username":"alcifra","password":"owner-pass","rotation_period":86400,"ttl":80000}}""";
            }
            else if (IncludeRuntime && path.EndsWith("/v1/database/static-creds/alcifra-runtime"))
            {
                body = """{"data":{"username":"alcifra_runtime","password":"runtime-pass","rotation_period":86400,"ttl":80000}}""";
            }
            else if (IncludeWebPush && path.EndsWith("/v1/secret/data/alcifra/webpush"))
            {
                body = """{"data":{"data":{"publicKey":"BPub","privateKey":"priv"}}}""";
            }
            else if (IncludeArchiveSigning && path.EndsWith("/v1/secret/data/alcifra/archive-signing"))
            {
                body = JsonSerializer.Serialize(new { data = new { data = new { current = PkiIssueJson(), previous = "-----BEGIN CERTIFICATE-----\nretired\n-----END CERTIFICATE-----\n" } } });
            }
            else if (path.EndsWith("/v1/secret/data/alcifra/openiddict"))
            {
                // Two PKI-issue JSON blobs (as openbao-init stores them), each carrying a real cert + key PEM.
                body = JsonSerializer.Serialize(new { data = new { data = new { signing = PkiIssueJson(), encryption = PkiIssueJson() } } });
            }
            else
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task Reads_kv_secrets_and_composes_the_connection_string_from_a_dynamic_credential()
    {
        var handler = new FakeOpenBaoHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var options = new OpenBaoOptions
        {
            Address = "http://openbao.test:8200",
            RoleId = "the-role",
            SecretId = "the-secret",
            KvMount = "secret",
            DatabaseRole = "alcifra",
            DatabaseOwnerStaticRole = "alcifra-owner",
            DatabaseConnectionTemplate = "Host=db;Port=5432;Database=alcifra",
        };

        var data = await new OpenBaoSecretsReader(http, options).ReadAsync();

        // AppRole login used the configured ids; subsequent reads carried the returned token.
        Assert.Equal("the-role", handler.SentRoleId);
        Assert.Equal("the-secret", handler.SentSecretId);
        Assert.Equal("test-token", handler.SentToken);

        // Static KV secrets mapped to their config keys.
        Assert.Equal("AK123", data["ObjectStorage:AccessKey"]);
        Assert.Equal("SK456", data["ObjectStorage:SecretKey"]);
        Assert.Equal("smtp-user", data["Smtp:User"]);
        Assert.Equal("smtp-pass", data["Smtp:Password"]);
        Assert.Equal("boot-secret", data["Bootstrap:PlatformAdministrator:ClientSecret"]);

        // Dynamic Postgres credential composed with the non-secret template.
        Assert.Equal("Host=db;Port=5432;Database=alcifra;Username=v-role-abc;Password=dyn-pass-xyz", data["ConnectionStrings:Default"]);

        // The migration-owner credential — the OpenBao-rotated static-role password — composed into a separate
        // connection string (ADRs "Dedicated migration owner role" + "OpenBao static-role rotation").
        Assert.Equal("Host=db;Port=5432;Database=alcifra;Username=alcifra;Password=owner-pass", data["ConnectionStrings:Migration"]);
    }

    [Fact]
    public async Task Reads_the_vapid_key_pair_when_provisioned_and_leaves_push_off_when_not()
    {
        var options = new OpenBaoOptions { Address = "http://openbao.test:8200", RoleId = "r", SecretId = "s" };

        using var withKeys = new HttpClient(new FakeOpenBaoHandler { IncludeWebPush = true }) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var data = await new OpenBaoSecretsReader(withKeys, options).ReadAsync();
        Assert.Equal("BPub", data["WebPush:VapidPublicKey"]);
        Assert.Equal("priv", data["WebPush:VapidPrivateKey"]);

        // Not provisioned (404): optional, so the stack still starts, with push off.
        using var without = new HttpClient(new FakeOpenBaoHandler()) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var none = await new OpenBaoSecretsReader(without, options).ReadAsync();
        Assert.False(none.ContainsKey("WebPush:VapidPublicKey"));
        Assert.False(none.ContainsKey("WebPush:VapidPrivateKey"));
    }

    // ADR 0961: the archive signing key, current and retired, when provisioned; nothing (and archives refused) when not.
    [Fact]
    public async Task Reads_the_archive_signing_key_and_its_history_when_provisioned()
    {
        var options = new OpenBaoOptions { Address = "http://openbao.test:8200", RoleId = "r", SecretId = "s" };

        using var withKey = new HttpClient(new FakeOpenBaoHandler { IncludeArchiveSigning = true }) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var data = await new OpenBaoSecretsReader(withKey, options).ReadAsync();
        Assert.Contains("-----BEGIN CERTIFICATE-----", data["OfflineArchive:SigningCertificatePem"]);
        Assert.False(string.IsNullOrEmpty(data["OfflineArchive:SigningKeyPem"]));
        Assert.Contains("retired", data["OfflineArchive:PreviousSigningCertificatesPem"]);

        using var without = new HttpClient(new FakeOpenBaoHandler()) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var none = await new OpenBaoSecretsReader(without, options).ReadAsync();
        Assert.False(none.ContainsKey("OfflineArchive:SigningCertificatePem"));
    }

    [Fact]
    public async Task No_static_owner_role_omits_the_migration_connection_string()
    {
        // The static role isn't provisioned (404 from static-creds): the reader falls back (no Migration key) so
        // migrations use the Default connection, unchanged.
        var handler = new FakeOpenBaoHandler { IncludeOwner = false };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var options = new OpenBaoOptions
        {
            Address = "http://openbao.test:8200",
            RoleId = "r",
            SecretId = "s",
            DatabaseOwnerStaticRole = "alcifra-owner", // set, but the role returns 404
            DatabaseConnectionTemplate = "Host=db;Port=5432;Database=alcifra",
        };

        var data = await new OpenBaoSecretsReader(http, options).ReadAsync();

        Assert.True(data.ContainsKey("ConnectionStrings:Default"));
        Assert.False(data.ContainsKey("ConnectionStrings:Migration"));
    }

    [Fact]
    public async Task Reads_openiddict_certificates_that_load_with_a_private_key()
    {
        var handler = new FakeOpenBaoHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var options = new OpenBaoOptions { Address = "http://openbao.test:8200", RoleId = "r", SecretId = "s" };

        var data = await new OpenBaoSecretsReader(http, options).ReadAsync();

        Assert.Contains("-----BEGIN CERTIFICATE-----", data["OpenIddict:SigningCertificatePem"]);
        Assert.Contains("-----BEGIN CERTIFICATE-----", data["OpenIddict:EncryptionCertificatePem"]);
        using var signing = OpenIddictCertificateLoader.FromPem(data["OpenIddict:SigningCertificatePem"]!, data["OpenIddict:SigningKeyPem"]!);
        Assert.True(signing.HasPrivateKey);
        using var encryption = OpenIddictCertificateLoader.FromPem(data["OpenIddict:EncryptionCertificatePem"]!, data["OpenIddict:EncryptionKeyPem"]!);
        Assert.True(encryption.HasPrivateKey);
    }

    // Builds a `bao write -format=json pki/issue/...` response body carrying a fresh self-signed cert + key.
    private static string PkiIssueJson()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=alcifra-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(1));
        return JsonSerializer.Serialize(new { data = new { certificate = cert.ExportCertificatePem(), private_key = rsa.ExportRSAPrivateKeyPem() } });
    }

    [Fact]
    public async Task No_database_template_skips_the_dynamic_credential()
    {
        var handler = new FakeOpenBaoHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var options = new OpenBaoOptions
        {
            Address = "http://openbao.test:8200",
            RoleId = "r",
            SecretId = "s",
            DatabaseConnectionTemplate = "", // no dynamic DB cred
        };

        var data = await new OpenBaoSecretsReader(http, options).ReadAsync();

        Assert.False(data.ContainsKey("ConnectionStrings:Default"));
        Assert.Equal("AK123", data["ObjectStorage:AccessKey"]);
    }

    [Fact]
    public async Task Direct_and_replica_templates_use_the_runtime_static_username_without_a_password()
    {
        // ADR 1260: Default goes through PgBouncer in transaction pooling mode; Direct names the primary for the
        // startup seed lock and readiness probe, ReadReplica tries the hot standby. Both carry the runtime
        // static role's username and NO Password, so RefreshableDatabasePassword supplies the rotating secret on
        // every new physical connection.
        var handler = new FakeOpenBaoHandler { IncludeRuntime = true };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var options = new OpenBaoOptions
        {
            Address = "http://openbao.test:8200",
            RoleId = "r",
            SecretId = "s",
            DatabaseConnectionTemplate = "Host=pgbouncer;Port=6432;Database=alcifra",
            DatabaseRuntimeStaticRole = "alcifra-runtime",
            DatabaseOwnerStaticRole = "alcifra-owner",
            DatabaseDirectConnectionTemplate = "Host=pg;Port=5432;Database=alcifra",
            DatabaseReplicaConnectionTemplate = "Host=pg-replica;Port=5432;Database=alcifra;",
        };

        var data = await new OpenBaoSecretsReader(http, options).ReadAsync();

        Assert.Equal("Host=pgbouncer;Port=6432;Database=alcifra;Username=alcifra_runtime", data["ConnectionStrings:Default"]);
        Assert.Equal("Host=pg;Port=5432;Database=alcifra;Username=alcifra_runtime", data["ConnectionStrings:Direct"]);
        Assert.Equal("Host=pg-replica;Port=5432;Database=alcifra;Username=alcifra_runtime", data["ConnectionStrings:ReadReplica"]);
        Assert.DoesNotContain("Password", data["ConnectionStrings:Direct"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Password", data["ConnectionStrings:ReadReplica"], StringComparison.OrdinalIgnoreCase);
        // Migrations must stay DIRECT even though Default is pooled: EF's migration lock is session-level and
        // PgBouncer's transaction pooling cannot hold it. The owner credential carries its own password.
        Assert.Equal("Host=pg;Port=5432;Database=alcifra;Username=alcifra;Password=owner-pass", data["ConnectionStrings:Migration"]);
    }

    [Fact]
    public async Task Direct_and_replica_templates_are_ignored_without_the_runtime_static_role()
    {
        // The legacy dynamic credential is read once and cannot be refreshed; composing extra endpoints with it
        // would hand them a password that dies after its lease. They stay unset (and the app uses Default for
        // both operations, as it always did without Direct/ReadReplica).
        var handler = new FakeOpenBaoHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://openbao.test:8200/") };
        var options = new OpenBaoOptions
        {
            Address = "http://openbao.test:8200",
            RoleId = "r",
            SecretId = "s",
            DatabaseConnectionTemplate = "Host=pgbouncer;Port=6432;Database=alcifra",
            DatabaseOwnerStaticRole = "alcifra-owner",
            DatabaseDirectConnectionTemplate = "Host=pg;Port=5432;Database=alcifra",
            DatabaseReplicaConnectionTemplate = "Host=pg-replica;Port=5432;Database=alcifra",
        };

        var data = await new OpenBaoSecretsReader(http, options).ReadAsync();

        Assert.Contains("Password=", data["ConnectionStrings:Default"]); // legacy dynamic path unchanged
        Assert.False(data.ContainsKey("ConnectionStrings:Direct"));
        Assert.False(data.ContainsKey("ConnectionStrings:ReadReplica"));
        // Migrations still take the direct template when one is configured (owner credential, own password).
        Assert.Equal("Host=pg;Port=5432;Database=alcifra;Username=alcifra;Password=owner-pass", data["ConnectionStrings:Migration"]);
    }
}
