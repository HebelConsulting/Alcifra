using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Alcifra.ApiClient;
using Alcifra.ApiClient.PasswordStore;
using Alcifra.ModuleAbi;
using Alcifra.SelfHosting;
using Microsoft.Extensions.Logging;

namespace Alcifra.ManualCapture;

/// <summary>
/// The capture-only strict tenant behind the manual's sealed-flow figures (#2590): one tenant in mode <c>Strict</c> on
/// the local self-hosted stack, one invented reader key with its private half in a throwaway PFX, and one PDF document
/// filed under it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a tenant of its own, local and disposable.</b> The strict figures must be captured against a real strict
/// server — a fixture cannot show an envelope being parsed, a reader's certificate being asked of the module, or the
/// refusal a missing key produces. The live kiosk is never a capture target; this tenant lives only for the duration of
/// the capture run and is seeded exactly as a real strict tenant is provisioned (ADR 0890): through the platform
/// administrator, with the staged TestModule licensed and a reader certificate enrolled through the module's own
/// enrolment route.
/// </para>
/// <para>
/// <b>The reader key is INVENTED and capture-only.</b> It is an ephemeral RSA-2048 self-signed certificate whose private
/// half exists only in a mode-0600 PFX file for this run; the desktop's headless live-screenshot hook is handed the file
/// path by environment variable and never writes the key anywhere else. No real person's key appears in a figure
/// (ADR 1099). The certificate is renamed to <see cref="KeyLabel"/> so the "insert your key" refusal names the same
/// invented key the fixture path shows.
/// </para>
/// </remarks>
public static class StrictCaptureFixture
{
    /// <summary>The tenant's name — the mode is read from configuration by this name (ADR 0825).</summary>
    public const string TenantName = "StrictCapture";

    /// <summary>The single repository the strict capture tenant files its document in.</summary>
    public const string RepositoryName = "Strict Repository";

    /// <summary>The folder the phone/tablet figures open the document in — the repository root also carries the
    /// tenant's provisioning folders (the core's container, the licence), which the tablet's folder pane would
    /// otherwise show beside the invoice (#2590).</summary>
    public const string PhoneFolderName = "Invoices";

    /// <summary>The document both strict desktop figures select (its name is the stem of the uploaded PDF's file name).</summary>
    public const string DocumentName = "Strict invoice AG-2026-031";

    /// <summary>The invented reader key's label shown in the sealed-state figure.</summary>
    public const string KeyLabel = "Office key";

    /// <summary>The password-store entry the strict password figure opens (#2590).</summary>
    public const string PasswordEntryName = "Intranet login";

    /// <summary>The capture-only platform administrator bootstrap credentials for the local stack.</summary>
    public const string PlatformAdminClientId = "manual-strict-capture-platform-admin";
    public const string PlatformAdminClientSecret = "manual-strict-capture-platform-secret";

    /// <summary>The capture tenant administrator's display name, shown in the web app bar.</summary>
    public const string AdminDisplayName = "Strict Capture";

    /// <summary>The environment variable naming the throwaway PFX file for the headless desktop hook.</summary>
    public const string KeyFileEnvironmentVariable = "ALCIFRA_CAPTURE_KEY_FILE";

    /// <summary>The environment variable asking the headless desktop hook to use no software key at all.</summary>
    public const string NoSoftwareKeysEnvironmentVariable = "ALCIFRA_CAPTURE_NO_SOFTWARE_KEYS";

    /// <summary>What the capture needs to sign in, to render the desktop strict figures, and to log the web figure in.</summary>
    public sealed record Setup(
        string AdminToken, string AdminEmail, string AdminPassword, string KeyFilePath, string KeyDirectory);

    /// <summary>What the phone capture needs to sign in to the strict capture tenant (#2590): the administrator's
    /// credentials; the phone enrols its own key through the product's self-service route.</summary>
    public sealed record PhoneSetup(string AdminEmail, string AdminPassword);

    private sealed record TenantContext(
        Guid TenantId, Guid AdminId, string AdminEmail, string AdminPassword, string Token,
        ApiCore Core, DocumentsClient Documents, JsonElement Repository, string RepositoryChildren)
    {
        public Guid RepositoryId => Repository.GetProperty("id").GetGuid();
    }

    /// <summary>
    /// Boots the strict capture tenant on <paramref name="baseUrl"/>: provisions it, activates the TestModule, enrols
    /// the invented reader key, files the PDF, and writes the throwaway PFX for the desktop capture process.
    /// </summary>
    public static async Task<Setup> EnsureAsync(string baseUrl, ECDsa vendorKey, ILogger log)
    {
        var context = await CreateTenantAsync(baseUrl, vendorKey, log);
        var (adminId, adminEmail, password, token, core, documents, repositoryChildren) =
            (context.AdminId, context.AdminEmail, context.AdminPassword, context.Token,
                context.Core, context.Documents, context.RepositoryChildren);

        var principalId = (await (await core.Http.GetAsync("api/service-accounts")).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("serviceAccounts").EnumerateArray()
            .Single(account => account.GetProperty("name").GetString() == "Module: Test Module")
            .GetProperty("id").GetGuid();
        var certificateFolder = (await (await core.Http.PostAsJsonAsync("api/repositories",
                new { name = "Reader certificates" }))
            .Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await core.Http.PutAsJsonAsync($"api/documents/{certificateFolder}/acl-entries/service-accounts/{principalId}",
            new { canSee = true, canReadContent = true, canEditContent = true, canEditIndexData = true, canCreateSubItems = true }))
            .EnsureSuccessStatusCode();

        var (pem, pkcs12) = NewReaderKey(adminEmail);
        using var enrolledResponse = await core.Http.PostAsJsonAsync(
            $"api/test-module/reader-certificates?parentId={certificateFolder}",
            new { userId = adminId, certificatePem = pem });
        enrolledResponse.EnsureSuccessStatusCode();
        var certificateId = (await enrolledResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var certificateLinks = await documents.GetDocumentLinksAsync($"/api/documents/{certificateId}");
        await documents.RenameAsync(
            certificateLinks.Href("self") ?? throw new InvalidOperationException("The enrolled certificate advertises no self rel."),
            KeyLabel);

        // The password-store entry the strict password figure opens (#2590). My Passwords is the caller's own store:
        // its entries seal on the client to the reader certificates the server names — here the invented Office key.
        var passwords = new PasswordStoreClient(core);
        var myPasswords = await passwords.EnsureMyPasswordsAsync();
        if (!myPasswords.CanCreateEntries)
        {
            throw new InvalidOperationException(
                $"the strict capture tenant's My Passwords offers no new entries — its readers have no certificate the "
                + "store can seal to (StrictCaptureFixture enrolled Office key before creating it).");
        }

        await passwords.CreateEntryAsync(myPasswords, PasswordEntryName, new PasswordEntryContent(
            "Strict-Capture-Pass-2026!",
            [
                new PasswordEntryField(PasswordEntryFieldNames.Url, "https://intranet.strict.example/login"),
                new PasswordEntryField(PasswordEntryFieldNames.UserName, "strict.admin"),
                new PasswordEntryField(PasswordEntryFieldNames.Notes, "Sealed in the strict capture tenant."),
            ]));

        await UploadSampleAsync(documents, repositoryChildren);

        var keyDirectory = Directory.CreateTempSubdirectory("alcifra-capture-key-").FullName;
        var keyFilePath = Path.Combine(keyDirectory, "reader.pfx");
        await File.WriteAllBytesAsync(keyFilePath, pkcs12);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(keyDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(keyFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        log.LogInformation("[strict-capture] {Tenant} ready: reader key '{Label}', document '{Document}'",
            TenantName, KeyLabel, DocumentName);
        return new Setup(token, adminEmail, password, keyFilePath, keyDirectory);
    }

    /// <summary>
    /// Boots the strict capture tenant for the phone figures (#2590): the same disposable tenant and PDF, but with
    /// certificate self-service open, the possession binding (an emulator key's certificate carries no e-mail address)
    /// and the unattested-hardware switch on, so the phone's own keystore key can enrol and read the document through
    /// an envelope. The core registry answers reader certificates when the staged TestModule licenses enrolment.
    /// </summary>
    public static async Task<PhoneSetup> EnsurePhoneAsync(string baseUrl, ECDsa vendorKey, ILogger log)
    {
        var context = await CreateTenantAsync(baseUrl, vendorKey, log);
        await AllowPhoneEnrolmentAsync(context.Core, context.RepositoryId);
        var folderChildren = await CreateFolderAsync(context.Core, context.Documents, context.RepositoryChildren, PhoneFolderName);
        await UploadSampleAsync(context.Documents, folderChildren);

        log.LogInformation(
            "[strict-capture] {Tenant} ready for the phone: certificate self-service open, unattested/emulator keys admitted, document '{Document}'",
            TenantName, DocumentName);
        return new PhoneSetup(context.AdminEmail, context.AdminPassword);
    }

    private static async Task<TenantContext> CreateTenantAsync(string baseUrl, ECDsa vendorKey, ILogger log)
    {
        ApiClientSettings.ApiRootUrl = baseUrl;
        var (clientId, clientSecret) = (PlatformAdminClientId, PlatformAdminClientSecret);
        using var anonymous = new HttpClient { BaseAddress = new Uri(baseUrl) };
        using var tokenResponse = await anonymous.PostAsync("connect/token", new FormUrlEncodedContent(
            new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
            }));
        tokenResponse.EnsureSuccessStatusCode();
        var platformToken = (await tokenResponse.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;

        using var platform = new HttpClient { BaseAddress = new Uri(baseUrl) };
        platform.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", platformToken);

        var email = $"strict-capture-{Guid.NewGuid():N}@capture.alcifra.test";
        using var created = await platform.PostAsJsonAsync("api/tenants", new
        {
            name = TenantName,
            administratorEmail = email,
            administratorDisplayName = AdminDisplayName,
            repositoryName = RepositoryName,
        });
        if (!created.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"could not provision {TenantName}: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        }

        var tenant = await created.Content.ReadFromJsonAsync<JsonElement>();
        var tenantId = tenant.GetProperty("id").GetGuid();
        var admin = tenant.GetProperty("tenantAdministrator");
        var adminId = admin.GetProperty("id").GetGuid();
        var adminEmail = admin.GetProperty("email").GetString() ?? email;
        var password = admin.GetProperty("password").GetString()!;
        var token = await SelfHostedLogin.GetUserTokenAsync(baseUrl, adminEmail, password);

        var core = new ApiCore(token);
        var documents = new DocumentsClient(core, () => throw new InvalidOperationException(
            "The strict capture fixture files documents; reminders are not part of it."));
        var repository = await RepositoryAsync(core, RepositoryName);
        var repositoryChildren = Href(repository, "children");

        // The staged TestModule is the tenant's reader-certificate source (ADR 0890): file a signed licence and
        // activate it.
        var licence = JsonSerializer.Serialize(
            new TenantLicense(["test-module"], tenantId, DateOnly.FromDateTime(DateTime.UtcNow.AddYears(1)),
                ModuleAbiVersion.Major, string.Empty).Sign(vendorKey),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var licenceId = await documents.UploadFileAsync(repositoryChildren, "test-module licence.json",
            Encoding.UTF8.GetBytes(licence));
        (await core.Http.PutAsJsonAsync("api/modules/test-module/license", new { licenseDocumentId = licenceId }))
            .EnsureSuccessStatusCode();

        return new TenantContext(tenantId, adminId, adminEmail, password, token, core, documents, repository, repositoryChildren);
    }

    internal static async Task AllowPhoneEnrolmentAsync(ApiCore core, Guid repositoryId)
    {
        using (var read = await core.Http.GetAsync("/api/certificate-settings"))
        {
            read.EnsureSuccessStatusCode();
            using var put = new HttpRequestMessage(HttpMethod.Put, "/api/certificate-settings")
            {
                Content = JsonContent.Create(new
                {
                    selfServiceEnabled = true,
                    parentFolderId = repositoryId,
                    unattestedAllowed = true,
                }),
            };
            put.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag?.Tag);
            using var saved = await core.Http.SendAsync(put);
            if (!saved.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"the strict phone capture fixture could not open certificate self-service: "
                    + $"{(int)saved.StatusCode} {await saved.Content.ReadAsStringAsync()}");
            }
        }

        using (var read = await core.Http.GetAsync("/api/certificate-policy"))
        {
            read.EnsureSuccessStatusCode();
            var node = JsonNode.Parse(await read.Content.ReadAsStringAsync())!.AsObject();
            node["binding"] = "possession";
            node["sanMustMatchAccount"] = false;
            node["phoneKeyAuthentication"] = "none";
            node["phoneKeyAuthenticationSource"] = "core";
            node["phoneKeySoftwareAllowed"] = false;
            node["issuerTrustedAllowed"] = false;
            using var put = new HttpRequestMessage(HttpMethod.Put, "/api/certificate-policy")
            {
                Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            put.Headers.TryAddWithoutValidation("If-Match", read.Headers.ETag?.Tag);
            using var saved = await core.Http.SendAsync(put);
            if (!saved.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(
                    $"the strict phone capture fixture could not set the certificate policy: "
                    + $"{(int)saved.StatusCode} {await saved.Content.ReadAsStringAsync()}");
            }
        }
    }

    private static async Task<string> CreateFolderAsync(
        ApiCore core, DocumentsClient documents, string childrenHref, string name)
    {
        using var created = await core.Http.PostAsJsonAsync(childrenHref, new { name });
        if (!created.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"the strict capture fixture could not create folder '{name}': "
                + $"{(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        }

        var folderId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var links = await documents.GetDocumentLinksAsync($"/api/documents/{folderId}");
        return links.Href("children")
            ?? throw new InvalidOperationException($"The folder '{name}' advertises no children rel.");
    }

    private static async Task UploadSampleAsync(DocumentsClient documents, string repositoryChildren)
    {
        // UploadFileAsync encrypts the bytes when the tenant instructs it (ADR 0818/B2), so the uploader is the real
        // client path a strict tenant requires.
        var sample = Path.Combine(Paths.RepoRoot(), "src", "Alcifra.Api", "DemoData", "manual", "alpenglas-invoice.pdf");
        await documents.UploadFileAsync(repositoryChildren, $"{DocumentName}.pdf", await File.ReadAllBytesAsync(sample));
    }

    /// <summary>Removes the throwaway key file and its directory once the captures have finished.</summary>
    public static void Cleanup(Setup setup)
    {
        try
        {
            if (Directory.Exists(setup.KeyDirectory))
            {
                Directory.Delete(setup.KeyDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // A leftover temp key directory is harmless; the capture result is what matters.
        }
    }

    private static async Task<JsonElement> RepositoryAsync(ApiCore core, string name)
    {
        var repositories = await core.Http.GetFromJsonAsync<JsonElement>("/api/repositories");
        return repositories.GetProperty("repositories").EnumerateArray()
            .First(r => r.GetProperty("name").GetString() == name);
    }

    private static string Href(JsonElement resource, string rel) =>
        resource.GetProperty("links").EnumerateArray()
            .First(l => l.GetProperty("rel").GetString() == rel)
            .GetProperty("href").GetString()!;

    private static (string CertificatePem, byte[] Pfx) NewReaderKey(string email)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={email}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, critical: false));
        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return (certificate.ExportCertificatePem(), certificate.Export(X509ContentType.Pkcs12));
    }
}
