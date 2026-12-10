namespace Alcifra.Api.Configuration;

// Fail-fast production hardening (ADR "Fail-fast production hardening"): refuses to start outside Development
// when a dev-grade setting is present. This check is WHY the product can be called production software rather
// than merely hoped to be one (ADR 0714): the dev-grade defaults exist for the demo stack, and this is what
// stops them reaching anywhere else — prose turned into enforced
// checks. Runs only when the environment isn't Development, so local dev + the (Development-hosted) test suites
// are unaffected. Every violation is a real misconfiguration — there is deliberately no bypass flag.
public static class ProductionReadinessValidator
{
    private const string DevBootstrapSecret = "dev-bootstrap-secret";
    private const string DevMinioCredential = "minioadmin";

    /// <param name="serverVersion">
    /// The running build's version; defaults to this assembly's. A PARAMETER rather than a direct read of
    /// <see cref="ServerBuildInfo.Version"/> so the check is testable: a test assembly is never stamped, so a
    /// static read would make every "clean production config" case fail for a reason the test is not about.
    /// </param>
    public static IReadOnlyList<string> Validate(IConfiguration configuration, IHostEnvironment environment, string? serverVersion = null)
    {
        var violations = new List<string>();
        if (environment.IsDevelopment())
        {
            return violations; // dev + tests: no checks
        }

        // OpenIddict would fall back to development certificates when the signing/encryption PEMs aren't sourced
        // (from OpenBao, ADR 0339, or provided directly). Dev certs are ephemeral and must never sign real tokens.
        if (string.IsNullOrWhiteSpace(configuration["OpenIddict:SigningCertificatePem"])
            || string.IsNullOrWhiteSpace(configuration["OpenIddict:EncryptionCertificatePem"]))
        {
            violations.Add("OpenIddict signing/encryption certificates are not configured — the app would fall back to development certificates. Source them from OpenBao (ADR 0339) or provide the PEMs.");
        }

        // An unstamped build cannot say which code is running. That makes the desktop's "are you behind this
        // deployment?" check meaningless (ADR 0512) and makes an incident report ambiguous about what was
        // deployed — the one question every post-mortem starts with. Same family as the dev-cert refusal below:
        // the deployment is missing something a production one must have (issue #425).
        if (string.Equals(serverVersion ?? ServerBuildInfo.Version, ServerBuildInfo.UnstampedVersion, StringComparison.Ordinal))
        {
            violations.Add($"This build is unstamped (serverVersion = {ServerBuildInfo.UnstampedVersion}) — build with -p:Version=<tag>, or pass --build-arg VERSION=<tag> to the Dockerfile, so the deployment can say which build it is.");
        }

        // Startup migration races across replicas; run migrations as a one-off step (the Helm chart defaults false).
        if (configuration.GetValue<bool>("App:ApplyMigrationsAtStartup"))
        {
            violations.Add("App:ApplyMigrationsAtStartup is true — run migrations as a one-off step instead (it races across replicas).");
        }

        // A plaintext IMAP port ships credentials unencrypted — dev only; production uses the implicit-TLS
        // port with a real certificate (ADR "IMAP endpoint (read-only, first slice)").
        if (configuration.GetValue<bool>("Imap:Enabled") && configuration.GetValue<int>("Imap:Port") != 0)
        {
            violations.Add("Imap:Port (plaintext IMAP) is configured — production must use Imap:TlsPort with a certificate only.");
        }

        // Demo-data seeding provisions a tenant admin with a known password — never in production.
        // ...and so is showing a login on the sign-in page (ADR 1075), refused on its own because it is set apart from
        // the seeding, so it can never be left on where a real password would be shown.
        if (!string.IsNullOrWhiteSpace(configuration["DemoSignIn:Password"]))
        {
            violations.Add("A login is shown on the sign-in page (DemoSignIn:*) — remove it from a production deployment.");
        }

        if (!string.IsNullOrWhiteSpace(configuration["Demo:Administrator:Password"]))
        {
            violations.Add("Demo-data seeding is configured (Demo:*) — remove it from a production deployment.");
        }

        // The known development bootstrap platform-admin secret.
        if (string.Equals(configuration["Bootstrap:PlatformAdministrator:ClientSecret"], DevBootstrapSecret, StringComparison.Ordinal))
        {
            violations.Add("Bootstrap:PlatformAdministrator:ClientSecret is the known development value — use a real secret (e.g. from OpenBao).");
        }

        // The signed door (#2710, slice 5; service ADR 0022): a public service address with no Ed25519 seed would
        // advertise an envelopeDoor rel nothing can mint — and the DEVELOPMENT derivation must never stand in for a
        // real key outside Development. Both, or neither.
        if (!string.IsNullOrWhiteSpace(configuration["Encryption:ServicePublicUrl"])
            && string.IsNullOrWhiteSpace(configuration["Encryption:Door:PrivateKey"]))
        {
            violations.Add("Encryption:ServicePublicUrl is set but Encryption:Door:PrivateKey is not — doors cannot be minted, and the development key must never sign production reads. Source the Ed25519 seed from OpenBao, or unset the public URL.");
        }

        // The known development MinIO credentials.
        if (string.Equals(configuration["ObjectStorage:AccessKey"], DevMinioCredential, StringComparison.Ordinal)
            || string.Equals(configuration["ObjectStorage:SecretKey"], DevMinioCredential, StringComparison.Ordinal))
        {
            violations.Add("ObjectStorage:AccessKey/SecretKey are the known development MinIO credentials — use real object-storage credentials.");
        }

        // TRUST-ANY-PROXY (#847, A05). These headers decide the scheme and host every generated URL carries and
        // the address the credential throttle counts against (ADR 0716), so a deployment that believes any peer
        // lets whoever can reach the process choose both. Empty lists are the DEV posture — right for the LAN
        // stack this was built for, where the Api is reachable only through Caddy (ADR 0473), and wrong
        // anywhere the pod or container can be reached directly.
        //
        // The refusal is on the COMBINATION, not on the flag: the chart turns TrustProxyHeaders on whenever its
        // Ingress is enabled, which is the ordinary production topology, so refusing the flag itself would stop
        // every such deployment from starting and leave no way to run behind an ingress at all.
        if (configuration.GetValue<bool>("App:TrustProxyHeaders") && !ProxyTrust.NamesAnyProxy(configuration))
        {
            violations.Add(
                $"App:TrustProxyHeaders is on but neither {ProxyTrust.ProxiesKey} nor {ProxyTrust.NetworksKey} "
                + "names a proxy, so X-Forwarded-* would be believed from ANY peer — whoever can reach this "
                + "process could choose the host its links carry and the address the sign-in throttle counts. "
                + "Name the proxy or its network (the chart's config.app.knownProxyNetworks defaults to the pod "
                + "CIDR).");
        }

        // A named entry that cannot be read is worth its own line, because it is INDISTINGUISHABLE from one
        // never written: without this, fixing a typo would look like it had worked while the refusal above kept
        // firing for a reason that names a different key.
        foreach (var invalid in ProxyTrust.Invalid(configuration))
        {
            violations.Add($"{invalid} — it is ignored, so it narrows nothing.");
        }

        // PLAINTEXT SECRETS AT REST (#847, A02). With no OpenBao address the transit encryptor resolves to
        // NullTransitEncryptor, which is a PASS-THROUGH: everything routed through it is stored exactly as
        // given. That is the dev-grade trade the demo stack is built on, and it is the same class of setting
        // as the dev certificates and the known MinIO credentials above.
        //
        // IT IS NOT ONLY TOTP, which is how this stayed small in people's heads — the comment at
        // NullTransitEncryptor names the MFA ADR, and the list has grown underneath it. The tenant's SMTP
        // password, the audit webhook's signing secret, a module's per-tenant settings and the mail ingest key
        // all ride the same seam. A deployment should not learn which of those were plaintext from a breach.
        //
        // And the DOWNGRADE is silent in the other direction: decryption deliberately passes through anything
        // without the vault prefix, so removing OpenBao from a working installation keeps serving while new
        // secrets start being written in the clear, with nothing to mark where the change happened.
        if (string.IsNullOrWhiteSpace(configuration["OpenBao:Address"]))
        {
            violations.Add(
                "OpenBao:Address is not configured, so the transit encryptor is the pass-through "
                + "NullTransitEncryptor and every secret it protects would be stored in PLAINTEXT — TOTP "
                + "secrets, tenant SMTP passwords, audit-webhook signing secrets, module settings and the mail "
                + "ingest key. Configure OpenBao (ADR 0338/0339) or run locally with "
                + "ASPNETCORE_ENVIRONMENT=Development.");
        }

        // The development Postgres password, unless a credential source (OpenBao) is composing the connection.
        var connectionString = configuration["ConnectionStrings:Default"] ?? "";
        if (string.IsNullOrWhiteSpace(configuration["OpenBao:Address"])
            && connectionString.Contains("Password=postgres", StringComparison.OrdinalIgnoreCase))
        {
            violations.Add("ConnectionStrings:Default uses the development Postgres password — use a real credential (or source it from OpenBao).");
        }

        // APNs (core #1805): all three settings or none — a half-configured sender would offer push to iPhones and then
        // fail every one of them silently.
        var apns = configuration.GetSection(Notifications.ApnsOptions.SectionName).Get<Notifications.ApnsOptions>();
        if (apns is { IsRelayPartlyConfigured: true })
        {
            violations.Add("Apns is only partly relayed — set Apns:RelayUrl, Apns:RelayInstallation and Apns:RelayToken together, or none of them.");
        }

        if (apns is { IsPartlyConfigured: true })
        {
            violations.Add("Apns is only partly configured — set Apns:KeyId, Apns:TeamId and Apns:PrivateKeyPem together, or none of them.");
        }

        // The offline-archive signing key (ADR 0961): certificate and key together, or neither (archives are then refused).
        var archiveSigning = configuration.GetSection(OfflineArchives.ArchiveSigningOptions.SectionName).Get<OfflineArchives.ArchiveSigningOptions>();
        if (archiveSigning is { IsPartlyConfigured: true })
        {
            violations.Add("OfflineArchive is only partly configured — set OfflineArchive:SigningCertificatePem and OfflineArchive:SigningKeyPem together, or neither.");
        }

        // A development test attestation root (ADR 0963): whoever generated it can attest any key as hardware. Seeded only in
        // Development, and refused here so the setting cannot travel; a row already trusted is refused at startup too
        // (AttestationRootCatalogueSeeder).
        if (!string.IsNullOrWhiteSpace(configuration[Infrastructure.Certificates.Attestation.AttestationCatalogue.TestRootPemKey]))
        {
            violations.Add($"{Infrastructure.Certificates.Attestation.AttestationCatalogue.TestRootPemKey} is set — a development test attestation root must never be trusted outside Development. Remove it.");
        }

        return violations;
    }

    public static void ThrowIfNotProductionReady(IConfiguration configuration, IHostEnvironment environment, string? serverVersion = null)
    {
        var violations = Validate(configuration, environment, serverVersion);
        if (violations.Count == 0)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Refusing to start in the '{environment.EnvironmentName}' environment with development-grade settings:{Environment.NewLine}"
            + string.Join(Environment.NewLine, violations.Select(v => $"  - {v}"))
            + $"{Environment.NewLine}Fix these, or run locally with ASPNETCORE_ENVIRONMENT=Development. See docs/deploy/README.md.");
    }
}
