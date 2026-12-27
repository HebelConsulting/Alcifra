using System.Net.Http.Json;
using System.Text.Json;
using Serilog;

namespace Alcifra.Api.Configuration;

// The raw-HTTP OpenBao client that reads the app's secrets (ADR "Secrets management with OpenBao"). Mirrors the
// no-client-library approach used for OpenSearch: plain HttpClient + System.Text.Json against OpenBao's REST
// API. AppRole login → client token → read the static KV v2 secrets + a dynamic Postgres credential, mapped to
// their IConfiguration keys. Kept separate from the ConfigurationProvider so it's unit-testable with a fake
// HttpClient, and reusable in the E2E against a real OpenBao container.
public sealed class OpenBaoSecretsReader
{
    private readonly HttpClient _http;
    private readonly OpenBaoOptions _options;

    public OpenBaoSecretsReader(HttpClient http, OpenBaoOptions options)
    {
        _http = http;
        _options = options;
    }

    public async Task<IDictionary<string, string?>> ReadAsync(CancellationToken cancellationToken = default)
    {
        // Config-provider time — the DI logging pipeline isn't built yet, so use Serilog's bootstrap logger
        // (Log.Logger, set at the very top of Program.cs) directly. OpenBao being unreachable/misconfigured is
        // service-impairing (the app can't source its secrets), so a failure logs Fatal before it propagates.
        string token;
        try
        {
            token = await LoginAsync(cancellationToken);
        }
        catch (Exception e)
        {
            Log.Fatal(e, "OpenBao AppRole login failed at {Address}; the app cannot source its secrets.", _options.Address);
            throw;
        }

        var data = new Dictionary<string, string?>();

        var objectStorage = await ReadKvAsync(token, "alcifra/objectstorage", cancellationToken);
        if (objectStorage.TryGetValue("accessKey", out var accessKey)) data["ObjectStorage:AccessKey"] = accessKey;
        if (objectStorage.TryGetValue("secretKey", out var secretKey)) data["ObjectStorage:SecretKey"] = secretKey;

        var smtp = await ReadKvAsync(token, "alcifra/smtp", cancellationToken);
        if (smtp.TryGetValue("user", out var smtpUser)) data["Smtp:User"] = smtpUser;
        if (smtp.TryGetValue("password", out var smtpPassword)) data["Smtp:Password"] = smtpPassword;

        var bootstrap = await ReadKvAsync(token, "alcifra/bootstrap", cancellationToken);
        if (bootstrap.TryGetValue("clientSecret", out var clientSecret)) data["Bootstrap:PlatformAdministrator:ClientSecret"] = clientSecret;

        // OpenIddict signing/encryption certs (ADR "OpenIddict certificates from OpenBao"). Optional — a
        // deployment provisioned before this slice won't have them, so the app falls back to dev certs. Each KV
        // field is the full JSON of a `bao write pki/issue/...` response; extract certificate + private_key.
        var openiddict = await ReadKvAsync(token, "alcifra/openiddict", cancellationToken, optional: true);
        if (openiddict.TryGetValue("signing", out var signingJson) && TryParsePkiIssue(signingJson, out var signingCert, out var signingKey))
        {
            data["OpenIddict:SigningCertificatePem"] = signingCert;
            data["OpenIddict:SigningKeyPem"] = signingKey;
        }
        if (openiddict.TryGetValue("encryption", out var encryptionJson) && TryParsePkiIssue(encryptionJson, out var encryptionCert, out var encryptionKey))
        {
            data["OpenIddict:EncryptionCertificatePem"] = encryptionCert;
            data["OpenIddict:EncryptionKeyPem"] = encryptionKey;
        }

        // The key that signs offline archives (ADR 0961): `current` is a PKI issue response like the OpenIddict ones,
        // `previous` the retired certificates' PEM, kept published so old archives verify. Optional: without it offline
        // archives are refused outside Development, and the existing `secret/data/alcifra/*` grant already covers it.
        var archiveSigning = await ReadKvAsync(token, "alcifra/archive-signing", cancellationToken, optional: true);
        if (archiveSigning.TryGetValue("current", out var archiveJson) && TryParsePkiIssue(archiveJson, out var archiveCert, out var archiveKey))
        {
            data["OfflineArchive:SigningCertificatePem"] = archiveCert;
            data["OfflineArchive:SigningKeyPem"] = archiveKey;
        }
        if (archiveSigning.TryGetValue("previous", out var archivePrevious)) data["OfflineArchive:PreviousSigningCertificatesPem"] = archivePrevious;

        // The VAPID key pair that signs Web Push requests (RFC 8292): phones and calendar clients (ADRs 0622, 0919).
        // Optional — without it push is simply off outside Development, which is what DavPushConfiguration does.
        var webPush = await ReadKvAsync(token, "alcifra/webpush", cancellationToken, optional: true);
        if (webPush.TryGetValue("publicKey", out var vapidPublic)) data["WebPush:VapidPublicKey"] = vapidPublic;
        if (webPush.TryGetValue("privateKey", out var vapidPrivate)) data["WebPush:VapidPrivateKey"] = vapidPrivate;

        // The APNs key that signs pushes to iPhones and iPads (core #1805): keyId, teamId and the .p8's PEM. Optional —
        // without it the installation sends no APNs pushes and offers none; partly set is refused in production.
        var apns = await ReadKvAsync(token, "alcifra/apns", cancellationToken, optional: true);
        if (apns.TryGetValue("keyId", out var apnsKeyId)) data["Apns:KeyId"] = apnsKeyId;
        if (apns.TryGetValue("teamId", out var apnsTeamId)) data["Apns:TeamId"] = apnsTeamId;
        if (apns.TryGetValue("privateKey", out var apnsKey)) data["Apns:PrivateKeyPem"] = apnsKey;
        // The vendor relay (core #2616): an installation on the official app pushes through it instead of holding the
        // vendor team's key. The three travel together.
        if (apns.TryGetValue("relayUrl", out var relayUrl)) data["Apns:RelayUrl"] = relayUrl;
        if (apns.TryGetValue("relayInstallation", out var relayInstallation)) data["Apns:RelayInstallation"] = relayInstallation;
        if (apns.TryGetValue("relayToken", out var relayToken)) data["Apns:RelayToken"] = relayToken;

        // The VENDOR side of the relay: enabled, and the installations it accepts (a JSON object of id to credential).
        var pushRelay = await ReadKvAsync(token, "alcifra/push-relay", cancellationToken, optional: true);
        if (pushRelay.TryGetValue("enabled", out var relayEnabled)) data["PushRelay:Enabled"] = relayEnabled;
        if (pushRelay.TryGetValue("credentials", out var relayCredentials)) data["PushRelay:CredentialsJson"] = relayCredentials;

        // Dynamic Postgres credential — OpenBao mints a short-lived role; compose the connection string from the
        // non-secret template + the issued username/password.
        if (!string.IsNullOrWhiteSpace(_options.DatabaseConnectionTemplate))
        {
            var template = _options.DatabaseConnectionTemplate.TrimEnd(';');
            (string Username, string Password)? runtime = null;
            if (!string.IsNullOrWhiteSpace(_options.DatabaseRuntimeStaticRole))
            {
                runtime = await ReadStaticDatabaseCredentialAsync(token, _options.DatabaseRuntimeStaticRole, cancellationToken);
            }

            if (runtime is { } active)
            {
                // The runtime connects as a FIXED login whose password OpenBao rotates, and the password is
                // deliberately ABSENT here: Npgsql refuses a password provider on a connection string that
                // already carries one, and the provider is the only thing that can keep this credential current
                // as it rotates. See IDatabasePasswordProvider for why a dynamic credential cannot do this job.
                // The username comes from OpenBao's own answer rather than from configuration, so the name the
                // app connects as cannot drift from the one OpenBao is rotating. The password in that same
                // response is deliberately DISCARDED: the provider fetches it at connect time, and baking a
                // snapshot in here would recreate the very staleness this change removes.
                data["ConnectionStrings:Default"] = $"{template};Username={active.Username}";
                ComposeRuntimeEndpoint(data, "Direct", _options.DatabaseDirectConnectionTemplate, active.Username);
                ComposeRuntimeEndpoint(data, "ReadReplica", _options.DatabaseReplicaConnectionTemplate, active.Username);
            }
            else
            {
                // Legacy path: one dynamic credential, read once, valid until its lease expires. Kept so a
                // deployment that has not provisioned the static role still starts — but it is the shape whose
                // expiry took the dev stack down, so it is not the default anywhere we provision.
                var (username, password) = await ReadDatabaseCredentialAsync(token, cancellationToken);
                data["ConnectionStrings:Default"] = $"{template};Username={username};Password={password}";
                if (!string.IsNullOrWhiteSpace(_options.DatabaseDirectConnectionTemplate)
                    || !string.IsNullOrWhiteSpace(_options.DatabaseReplicaConnectionTemplate))
                {
                    Log.Warning(
                        "OpenBao Direct/ReadReplica connection templates are set but static runtime role '{Role}' is not available; they stay unset because the dynamic credential cannot refresh them.",
                        _options.DatabaseRuntimeStaticRole);
                }
            }

            // Dedicated migration-owner credential (ADRs "Dedicated migration owner role" +
            // "OpenBao static-role rotation for the migration owner"): the schema-owning `alcifra` role,
            // whose password OpenBao owns + rotates as a database *static role*. Read the current password from
            // database/static-creds/<role> and compose ConnectionStrings:Migration. Optional — when the static
            // role isn't configured (empty option / not provisioned) migrations fall back to the Default
            // connection, so tests / non-OpenBao deployments are unaffected.
            //
            // ADR 1260: migrations stay on the DIRECT endpoint when Default goes through PgBouncer — EF's
            // migration lock is a session-level lock, which transaction pooling cannot hold. The direct template
            // names the same server without the pooler; the owner credential carries its own password, so it
            // needs no runtime static role.
            if (!string.IsNullOrWhiteSpace(_options.DatabaseOwnerStaticRole)
                && await ReadStaticDatabaseCredentialAsync(token, _options.DatabaseOwnerStaticRole, cancellationToken) is { } owner)
            {
                var migrationTemplate = string.IsNullOrWhiteSpace(_options.DatabaseDirectConnectionTemplate)
                    ? template
                    : _options.DatabaseDirectConnectionTemplate.TrimEnd(';');
                data["ConnectionStrings:Migration"] = $"{migrationTemplate};Username={owner.Username};Password={owner.Password}";
            }
        }

        Log.Debug("Read {Count} secret(s) from OpenBao at {Address}.", data.Count, _options.Address);
        return data;
    }

    // ADR 1260: an extra runtime endpoint (the direct primary for session semantics, or a read-only replica)
    // gets the same runtime username and no password, so OpenBaoDatabasePasswordProvider supplies the rotating
    // password on every physical connection, exactly as for ConnectionStrings:Default.
    private static void ComposeRuntimeEndpoint(
        IDictionary<string, string?> data, string connectionName, string template, string username)
    {
        if (string.IsNullOrWhiteSpace(template))
        {
            return;
        }

        data[$"ConnectionStrings:{connectionName}"] = $"{template.TrimEnd(';')};Username={username}";
    }

    /// <summary>
    /// The CURRENT password of the runtime's fixed database login — re-read on Npgsql's refresh schedule for as
    /// long as the process lives, which is the whole point (see <c>IDatabasePasswordProvider</c>).
    /// </summary>
    /// <remarks>
    /// Logs in afresh each call rather than reusing a token: the AppRole token has its own TTL (4h in the dev
    /// provisioning), shorter than the process lifetime, so a cached one would expire and reproduce the very
    /// staleness bug this exists to fix — one level up, and harder to see.
    /// </remarks>
    public async Task<string?> ReadRuntimeDatabasePasswordAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.DatabaseRuntimeStaticRole))
        {
            return null;
        }

        var token = await LoginAsync(cancellationToken);
        return (await ReadStaticDatabaseCredentialAsync(token, _options.DatabaseRuntimeStaticRole, cancellationToken))?.Password;
    }

    private async Task<string> LoginAsync(CancellationToken cancellationToken)
    {
        using var response = await _http.PostAsJsonAsync(
            "v1/auth/approle/login",
            new { role_id = _options.RoleId, secret_id = _options.SecretId },
            cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = await ReadJsonAsync(response, cancellationToken);
        return json.RootElement.GetProperty("auth").GetProperty("client_token").GetString()
            ?? throw new InvalidOperationException("OpenBao AppRole login returned no client token.");
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadKvAsync(string token, string path, CancellationToken cancellationToken, bool optional = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/{_options.KvMount}/data/{path}");
        request.Headers.Add("X-Vault-Token", token);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (optional && response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        response.EnsureSuccessStatusCode();
        using var json = await ReadJsonAsync(response, cancellationToken);

        // KV v2 nests the secret under data.data.
        var secret = json.RootElement.GetProperty("data").GetProperty("data");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in secret.EnumerateObject())
        {
            result[property.Name] = property.Value.GetString() ?? "";
        }

        return result;
    }

    private async Task<(string Username, string Password)> ReadDatabaseCredentialAsync(string token, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/database/creds/{_options.DatabaseRole}");
        request.Headers.Add("X-Vault-Token", token);
        using var response = await _http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = await ReadJsonAsync(response, cancellationToken);

        var creds = json.RootElement.GetProperty("data");
        return (creds.GetProperty("username").GetString() ?? "", creds.GetProperty("password").GetString() ?? "");
    }

    // Reads a database *static* credential (database/static-creds/<role>) — an OpenBao-managed, periodically
    // rotated password for a fixed DB user. Returns null when the static role isn't provisioned (404), so the
    // caller falls back to the Default connection.
    private async Task<(string Username, string Password)?> ReadStaticDatabaseCredentialAsync(string token, string role, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/database/static-creds/{role}");
        request.Headers.Add("X-Vault-Token", token);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        using var json = await ReadJsonAsync(response, cancellationToken);

        var creds = json.RootElement.GetProperty("data");
        return (creds.GetProperty("username").GetString() ?? "", creds.GetProperty("password").GetString() ?? "");
    }

    // Extracts the certificate + private_key PEMs from a stored `bao write -format=json pki/issue/...` response
    // (openbao-init stores the whole issue JSON in KV so no jq is needed in the init container).
    private static bool TryParsePkiIssue(string issueJson, out string certificate, out string privateKey)
    {
        certificate = string.Empty;
        privateKey = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(issueJson);
            var data = doc.RootElement.GetProperty("data");
            certificate = data.GetProperty("certificate").GetString() ?? "";
            privateKey = data.GetProperty("private_key").GetString() ?? "";
            return certificate.Length > 0 && privateKey.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
    }
}
