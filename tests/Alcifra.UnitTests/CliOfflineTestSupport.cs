using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;
using Alcifra.SealedArchive;
using Microsoft.Extensions.Logging;

namespace Alcifra.UnitTests;

/// <summary>Shared fixture for the <c>alcifra offline</c> command tests: a sealed road copy, a lazy cache, keys and isolated local paths.</summary>
public sealed class CliOfflineFixture : IDisposable
{
    private readonly Func<X509Certificate2Collection> _previousKeys;
    private readonly Func<IReadOnlyList<SoftwareCompositeKey>> _previousCompositeKeys;
    private readonly string _previousCliRoot;
    private readonly string _previousDeviceFile;
    private readonly string _previousSettingsFile;
    private readonly Func<string, string, ApiCore> _previousCoreFactory;
    private readonly Func<ApiCore, ILogger, CancellationToken, Task<IOfflineSigningKey>> _previousSigningResolver;
    private readonly Func<string, ILogger, string?> _previousPinReader;
    private readonly Func<string, IReadOnlyList<CardCertificates.Found>> _previousCardReader;
    private readonly Func<CardBeingUnlocked, Task<string?>>? _previousPinPrompt;
    private readonly HttpClient? _previousAuthenticated;
    private readonly HttpClient _previousAnonymous;

    public CliOfflineFixture()
    {
        _previousKeys = EnvelopeOpener.Keys;
        _previousCompositeKeys = EnvelopeOpener.CompositeKeys;
        _previousCliRoot = CliOfflinePaths.RootDirectory;
        _previousDeviceFile = OfflineDeviceIdentity.FilePath;
        _previousSettingsFile = OfflineSyncDeviceSettingsFile.FilePath;
        _previousCoreFactory = OfflineCliHost.CoreFactory;
        _previousSigningResolver = OfflineCliHost.SigningKeyResolver;
        _previousPinReader = OfflineCliHost.PinReader;
        _previousCardReader = CardCertificates.Reader;
        _previousPinPrompt = CardSession.PinPrompt;
        _previousAuthenticated = ApiCore.Authenticated;
        _previousAnonymous = ApiCore.Anonymous;

        TempDirectory = Directory.CreateTempSubdirectory("cli-offline-").FullName;
        CliOfflinePaths.RootDirectory = Path.Combine(TempDirectory, "offline");
        OfflineDeviceIdentity.FilePath = Path.Combine(TempDirectory, "offline-device.json");
        OfflineSyncDeviceSettingsFile.FilePath = Path.Combine(TempDirectory, "offline-sync-settings.json");
        Directory.CreateDirectory(CliOfflinePaths.RootDirectory);

        Reader = NewRsa("Road reader", X509KeyUsageFlags.KeyEncipherment);
        Signing = NewRsa("Installation signer", X509KeyUsageFlags.DigitalSignature);
        Recovery = NewRsa("Recovery");
        ExporterSigner = NewRsa("Exporter signer", X509KeyUsageFlags.DigitalSignature);
        OfflineSigner = NewEcdsa("Offline signer");

        EnvelopeOpener.Keys = () => new X509Certificate2Collection { Reader };
        EnvelopeOpener.CompositeKeys = static () => [];
        CardCertificates.Reader = _ => [];

        SigningKeyPemPath = Path.Combine(TempDirectory, "signing-key.pem");
        File.WriteAllText(SigningKeyPemPath, Signing.ExportCertificatePem());
        ExporterKeyPemPath = Path.Combine(TempDirectory, "exporter-key.pem");
        File.WriteAllText(ExporterKeyPemPath, ExporterSigner.ExportCertificatePem());
        RoadArchivePath = Path.Combine(TempDirectory, "road.alcifra");
        WriteSealedArchive(RoadArchivePath, Snapshot()).GetAwaiter().GetResult();
    }

    public string TempDirectory { get; }

    public string ApiRoot => "https://offline.example.test";

    public Guid TenantId { get; } = Guid.Parse("11111111-1111-1111-1111-111111111111");

    public Guid UserId { get; } = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public Guid RootId { get; } = Guid.Parse("33333333-3333-3333-3333-333333333333");

    public Guid FolderId { get; } = Guid.Parse("44444444-4444-4444-4444-444444444444");

    public Guid DocId { get; } = Guid.Parse("55555555-5555-5555-5555-555555555555");

    public Guid TargetDocId { get; } = Guid.Parse("66666666-6666-6666-6666-666666666666");

    public Guid ReadOnlyDocId { get; } = Guid.Parse("77777777-7777-7777-7777-777777777777");

    public Guid VersionId { get; } = Guid.Parse("88888888-8888-8888-8888-888888888888");

    public Guid TargetVersionId { get; } = Guid.Parse("99999999-9999-9999-9999-999999999999");

    public Guid ReadOnlyVersionId { get; } = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    public Guid MaskId { get; } = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    public Guid MaskVersionId { get; } = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    public Guid FieldId { get; } = Guid.Parse("dddddddd-dddd-dddd-dddd-dddddddddddd");

    public Guid AnnotationId { get; } = Guid.Parse("eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");

    public Guid MessageId { get; } = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");

    public Guid ReferenceId { get; } = Guid.Parse("12121212-1212-1212-1212-121212121212");

    public X509Certificate2 Reader { get; }

    public X509Certificate2 Signing { get; }

    public X509Certificate2 Recovery { get; }

    public X509Certificate2 ExporterSigner { get; }

    public X509Certificate2 OfflineSigner { get; }

    public string SigningKeyPemPath { get; }

    public string ExporterKeyPemPath { get; }

    public string RoadArchivePath { get; }

    public byte[] BaseContentBytes => Encoding.UTF8.GetBytes("base content");

    public byte[] TargetContentBytes => Encoding.UTF8.GetBytes("target content");

    public byte[] ReadOnlyContentBytes => Encoding.UTF8.GetBytes("read only");

    public string BaseSha => Sha(BaseContentBytes);

    public string TargetSha => Sha(TargetContentBytes);

    public string ReadOnlySha => Sha(ReadOnlyContentBytes);

    public static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static X509Certificate2 PublicOnly(X509Certificate2 certificate) => X509CertificateLoader.LoadCertificate(certificate.RawData);

    public static X509Certificate2 NewRsa(string name, X509KeyUsageFlags? usage = null)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        if (usage is { } flags)
        {
            request.CertificateExtensions.Add(new X509KeyUsageExtension(flags, critical: true));
        }

        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2));
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    public static X509Certificate2 NewEcdsa(string name)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        var serial = RandomNumberGenerator.GetBytes(12);
        using var made = request.Create(request.SubjectName, X509SignatureGenerator.CreateForECDsa(key),
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(2), serial);
        using var withKey = made.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    public byte[] Snapshot(string documentName = "Road document")
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var writer = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                writer.Write(text);
            }

            void PutBytes(string path, byte[] bytes)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(bytes);
            }

            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
                root = new { documentId = RootId, name = "Repo" },
                offline = true,
            }));
            Put("sync/source.json", JsonSerializer.Serialize(new
            {
                apiRoot = ApiRoot,
                tenantId = TenantId,
                exportedAt = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero),
            }));
            Put("principals/principals.json", JsonSerializer.Serialize(new
            {
                users = new[] { new { id = UserId, displayName = "Me", email = "me@example.com" } },
                serviceAccounts = Array.Empty<object>(),
                groups = Array.Empty<object>(),
            }));
            Put("masks/masks.json", JsonSerializer.Serialize(new[]
            {
                new
                {
                    maskId = MaskId,
                    wellKnown = false,
                    version = new { maskVersionId = MaskVersionId, name = "Case", versionNumber = 1 },
                    fields = new[] { new { fieldDefinitionId = FieldId, name = "Case number", dataType = 0 } },
                },
            }));
            Put("tree/documents.jsonl", Lines(
                new { id = RootId, name = "Repo", createdAt = "2026-01-01T00:00:00Z" },
                new { id = FolderId, parentId = RootId, name = "Folder", createdAt = "2026-01-01T00:00:00Z" },
                new { id = DocId, parentId = FolderId, name = documentName, maskVersionId = MaskVersionId, versionCount = 1, createdAt = "2026-01-01T00:00:00Z" },
                new { id = TargetDocId, parentId = FolderId, name = "Target document", versionCount = 1, createdAt = "2026-01-01T00:00:00Z" },
                new { id = ReadOnlyDocId, parentId = FolderId, name = "Read only", versionCount = 1, createdAt = "2026-01-01T00:00:00Z" }));
            Put("tree/versions.jsonl", Lines(
                // PDF originals: annotations apply only where they land on the document's own pages (ADR 1268).
                new { id = VersionId, documentId = DocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = BaseSha, blobRef = BaseSha, fileExtension = ".pdf" },
                new { id = TargetVersionId, documentId = TargetDocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = TargetSha, blobRef = TargetSha, fileExtension = ".pdf" },
                new { id = ReadOnlyVersionId, documentId = ReadOnlyDocId, versionNumber = 1, filedAt = "2026-01-01T00:00:00Z", sha256 = ReadOnlySha, blobRef = ReadOnlySha, fileExtension = ".pdf" }));
            Put("tree/index-data.jsonl", Lines(
                new { documentId = DocId, fieldDefinitionId = FieldId, value = "A", ordinal = 0 }));
            Put("tree/document-tags.jsonl", Lines(
                new { documentId = DocId, tag = "base-tag" }));
            Put("tree/annotations.jsonl", Lines(
                new
                {
                    id = AnnotationId,
                    documentId = DocId,
                    documentVersionId = VersionId,
                    pageIndex = 0,
                    kind = 0,
                    positionX = 0.1,
                    positionY = 0.2,
                    text = "Base note",
                    color = "#FFEB3B",
                    createdAt = "2026-01-01T00:00:00Z",
                }));
            Put("tree/chat.jsonl", Lines(
                new { id = MessageId, documentId = DocId, body = "Base message", createdAt = "2026-01-01T00:00:00Z" }));
            Put("tree/references.jsonl", Lines(
                new { id = ReferenceId, parentFolderId = FolderId, targetDocumentId = TargetDocId, createdAt = "2026-01-01T00:00:00Z" }));
            Put("sync/tags.jsonl", Lines(
                new { documentId = RootId, etag = "\"root\"", versions = Array.Empty<object>() },
                new { documentId = FolderId, etag = "\"folder\"", versions = Array.Empty<object>() },
                new { documentId = DocId, etag = "\"doc\"", currentVersionId = VersionId, versions = new[] { new { id = VersionId, versionNumber = 1, sha256 = BaseSha } } },
                new { documentId = TargetDocId, etag = "\"target\"", currentVersionId = TargetVersionId, versions = new[] { new { id = TargetVersionId, versionNumber = 1, sha256 = TargetSha } } },
                new { documentId = ReadOnlyDocId, etag = "\"readonly\"", currentVersionId = ReadOnlyVersionId, versions = new[] { new { id = ReadOnlyVersionId, versionNumber = 1, sha256 = ReadOnlySha } } }));
            Put("sync/capabilities.jsonl", Lines(
                new { documentId = RootId, canSee = true, canCreateSubItems = true, canEditIndexData = true, canAnnotate = true, canEditContent = true, canDelete = true, canMove = true },
                new { documentId = FolderId, canSee = true, canCreateSubItems = true, canEditIndexData = true, canAnnotate = true, canEditContent = true, canDelete = true, canMove = true },
                new { documentId = DocId, canSee = true, canReadContent = true, canEditContent = true, canEditIndexData = true, canAnnotate = true, canDelete = true, canMove = true, canCreateSubItems = true },
                new { documentId = TargetDocId, canSee = true },
                new { documentId = ReadOnlyDocId, canSee = true, canReadContent = true, canEditContent = false, canEditIndexData = false, canAnnotate = false, canDelete = false, canMove = false }));
            Put("sync/journal.jsonl", string.Empty);
            PutBytes($"blobs/{BaseSha}", BaseContentBytes);
            PutBytes($"blobs/{TargetSha}", TargetContentBytes);
            PutBytes($"blobs/{ReadOnlySha}", ReadOnlyContentBytes);
        }

        return buffer.ToArray();
    }

    public async Task<string> WriteSealedArchive(string path, byte[] snapshot, bool exporter = false)
    {
        using var input = new MemoryStream(snapshot);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        await using var output = File.Create(path);
        await using (var writer = new SealedArchiveWriter(output))
        {
            foreach (var entry in zip.Entries)
            {
                await using var stream = entry.Open();
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                await writer.AddAsync(entry.FullName, buffer.ToArray());
            }

            if (exporter)
            {
                var identity = new ArchiveSourceExporter("Archive exporter", "archive", SealedArchiveWriter.Thumbprint(ExporterSigner));
                await writer.CompleteExporterAsync("Road copy", DateTimeOffset.UtcNow, identity,
                    [new SealedArchiveRecipient("Me", ArchiveRecipientKind.Exporter, PublicOnly(Reader))], ExporterSigner);
            }
            else
            {
                await writer.CompleteAsync("Road copy", DateTimeOffset.UtcNow,
                    new ArchiveSource(ApiRoot, TenantId, "Tenant", "1"),
                    [
                        new SealedArchiveRecipient("Me", ArchiveRecipientKind.Exporter, PublicOnly(Reader)),
                        new SealedArchiveRecipient("Recovery certificate", ArchiveRecipientKind.Recovery, PublicOnly(Recovery)),
                    ],
                    Signing, [PublicOnly(Signing)]);
            }
        }

        return path;
    }

    public OfflineLazyCacheIdentity LazyIdentity(string anchorName = "Repo", Guid? rootId = null) =>
        new(ApiRoot, TenantId, UserId, rootId ?? RootId, anchorName, anchorName, "me@example.com");

    public string CreateLazyCache(string? rootDirectory = null, string anchorName = "Repo", string documentName = "Road document")
    {
        var root = rootDirectory ?? CliOfflinePaths.LazyCaches;
        var identity = LazyIdentity(anchorName);
        var cache = OpenOrCreateCacheAsync(root, identity, documentName).GetAwaiter().GetResult();
        var directory = cache.Directory;
        cache.Dispose();
        return directory;
    }

    public string RefreshLazyCache(string directory, string documentName)
    {
        var identity = LazyIdentity();
        var root = Path.GetDirectoryName(directory)!;
        var cache = OpenOrCreateCacheAsync(root, identity, documentName).GetAwaiter().GetResult();
        cache.Dispose();
        return directory;
    }

    private async Task<OfflineLazyCache> OpenOrCreateCacheAsync(string root, OfflineLazyCacheIdentity identity, string documentName) =>
        await OfflineLazyCache.OpenOrCreateAsync(
            root, identity, new ZipArchiveStorage(Snapshot(documentName)), [Reader],
            (envelope, token) => EnvelopeOpener.OpenRawSelfAddressedAsync(envelope, token));

    public async Task<OfflineWorkspace> OpenWorkspaceAsync() => await OfflineSurface.OpenWorkspaceAsync();

    public async Task<IReadOnlyList<SyncJournalEntry>> JournalAsync()
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync();
        return await workspace.Store.ReadJournalAsync();
    }

    public async Task SetStateAsync(Action<OfflineSyncState> change)
    {
        using var workspace = await OfflineSurface.OpenWorkspaceAsync();
        var state = await OfflineSyncState.LoadAsync(workspace.Store);
        change(state);
        await state.SaveAsync(workspace.Store);
    }

    public Task SetConflictAsync(Guid key, string status, OfflineSyncConflict? conflict, string? errorCode = null) =>
        SetStateAsync(state => state.Entries[key] = new OfflineEntryResult(
            status, errorCode, null, conflict, DateTimeOffset.UtcNow));

    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    public ApiCore Core(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) =>
        ApiCore.Over(new HttpClient(new FakeHandler(handler)) { BaseAddress = new Uri(ApiRoot.TrimEnd('/') + "/") });

    public sealed class FakeHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    public CliRun Run(params string[] args) => RunWith(null, null, args);

    public CliRun RunWith(string? url, string? token, params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (outBefore, errBefore) = (Console.Out, Console.Error);
        var urlBefore = Environment.GetEnvironmentVariable(ApiSettings.UrlVariable);
        var tokenBefore = Environment.GetEnvironmentVariable(ApiSettings.TokenVariable);
        var sessionBefore = Environment.GetEnvironmentVariable(Alcifra.Presentation.WireNames.SessionFileVariable);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            Environment.SetEnvironmentVariable(ApiSettings.UrlVariable, url);
            Environment.SetEnvironmentVariable(ApiSettings.TokenVariable, token);
            Environment.SetEnvironmentVariable(Alcifra.Presentation.WireNames.SessionFileVariable,
                Path.Combine(TempDirectory, $"no-session-{Guid.NewGuid():N}.json"));
            var exit = CliApp.Run(args);
            return new CliRun(exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(outBefore);
            Console.SetError(errBefore);
            Environment.SetEnvironmentVariable(ApiSettings.UrlVariable, urlBefore);
            Environment.SetEnvironmentVariable(ApiSettings.TokenVariable, tokenBefore);
            Environment.SetEnvironmentVariable(Alcifra.Presentation.WireNames.SessionFileVariable, sessionBefore);
        }
    }

    public string ContentFile(string name, string content)
    {
        var path = Path.Combine(TempDirectory, name);
        File.WriteAllText(path, content);
        return path;
    }

    public void Dispose()
    {
        EnvelopeOpener.Keys = _previousKeys;
        EnvelopeOpener.CompositeKeys = _previousCompositeKeys;
        CliOfflinePaths.RootDirectory = _previousCliRoot;
        OfflineDeviceIdentity.FilePath = _previousDeviceFile;
        OfflineSyncDeviceSettingsFile.FilePath = _previousSettingsFile;
        OfflineCliHost.CoreFactory = _previousCoreFactory;
        OfflineCliHost.SigningKeyResolver = _previousSigningResolver;
        OfflineCliHost.PinReader = _previousPinReader;
        CardCertificates.Reader = _previousCardReader;
        CardSession.PinPrompt = _previousPinPrompt;
        ApiCore.Authenticated = _previousAuthenticated;
        ApiCore.Anonymous = _previousAnonymous;
        try
        {
            Directory.Delete(TempDirectory, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of the test directory.
        }
    }

    private static string Lines(params object[] rows) =>
        string.Concat(rows.Select(row => JsonSerializer.Serialize(row) + "\n"));
}

public sealed record CliRun(int Exit, string Out, string Error)
{
    public string Combined => Out + "\n" + Error;

    public string[] OutLines => Out.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

/// <summary>A software offline-signing key for command tests: optionally reaches the CLI's installed card prompt, then signs normally.</summary>
public sealed class TestOfflineSigningKey(X509Certificate2 certificate, Guid deviceId) : IOfflineSigningKey
{
    public X509Certificate2 Certificate { get; } = certificate;

    public Guid DeviceId { get; } = deviceId;

    public int SignCalls { get; private set; }

    public List<string?> PromptAnswers { get; } = [];

    public bool UseCardPrompt { get; init; }

    public async Task<byte[]> SignAsync(OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken = default)
    {
        SignCalls++;
        if (UseCardPrompt && CardSession.PinPrompt is { } prompt)
        {
            PromptAnswers.Add(await prompt(new CardBeingUnlocked("Test token", "0001", "Digital Signature")));
        }

        return OfflineSignature.Sign(Certificate, algorithm, data);
    }
}

/// <summary>A small in-memory logger for asserting what a prompt or command logged.</summary>
public sealed class TestLogger : ILogger
{
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add(formatter(state, exception));
}
