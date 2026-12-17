using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.DesktopClient;
using Alcifra.DesktopClient.Services;
using Alcifra.DesktopClient.ViewModels;
using Alcifra.Localization;
using Alcifra.Messenger.Client;
using Alcifra.Messenger.Client.Api;
using Alcifra.Messenger.Client.Display;
using Alcifra.Messenger.Client.Offline;

namespace Alcifra.UiEndToEndTests;

// The desktop Messages tab reads a conversation from an opened .alcifra archive (#2646 slice 3, decision 4): the
// archive's messages/ section through the same Messenger client, read-only, with conversations and attachments opened
// only by the user's key. No server: an in-memory archive built like the exporter's.
[Collection(UiCollection.Name)]
public sealed class DesktopArchiveMessagesTests : IDisposable
{
    private readonly Func<X509Certificate2Collection> _keys = EnvelopeOpener.Keys;
    private readonly Func<CancellationToken, Task<EnrolledKeysAnswer>> _signedIn = EnvelopeOpener.SignedIn;
    private readonly X509Certificate2 _anna = NewCertificate("Anna");
    private readonly X509Certificate2 _tom = NewCertificate("Tom");
    private readonly Guid _annaId = Guid.NewGuid();
    private readonly Guid _tomId = Guid.NewGuid();

    public DesktopArchiveMessagesTests()
    {
        EnvelopeOpener.Keys = () => [_anna];
        EnvelopeOpener.SignedIn = _ => Task.FromResult(new EnrolledKeysAnswer([EnrolledKey.Of(_anna, "Anna's key")]));
    }

    public void Dispose()
    {
        EnvelopeOpener.Keys = _keys;
        EnvelopeOpener.SignedIn = _signedIn;
    }

    [Fact]
    public async Task The_Messages_tab_reads_the_archive_section_read_only_and_opens_a_conversation_with_the_key()
    {
        var (zip, conversationId, attachmentId, fileBytes) = BuildArchive();
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive));
        var tab = new MessagesTabViewModel(new TestShell(), () => api, NoLiveEvents.Instance, () => "anna@example.com", () => archive);

        await tab.DiscoverAsync();

        Assert.True(tab.IsOffered);
        Assert.True(tab.IsOfflineCopy);
        Assert.False(tab.CanWrite);
        Assert.False(await tab.MessageAsync(_tomId, "Tom"));
        Assert.False(await tab.HasKeyAsync(_tomId, "Tom"));

        await tab.LoadAsync();
        var row = Assert.Single(tab.Conversations);
        Assert.Equal(conversationId, row.Conversation.Id);
        Assert.Equal("Crew", row.Conversation.Name);
        Assert.True(row.Conversation.IsReadOnly);

        tab.Selected = row;
        var thread = tab.Thread!;
        await Eventually(() => thread.Bubbles.Count == 1 && thread.Bubbles[0].Text == "Hello from the copy");
        Assert.False(thread.CanWrite);
        Assert.True(thread.IsArchive);
        Assert.True(thread.IsHistory);
        Assert.Equal(Strings.Get("MsgArchiveReadOnly"), thread.HistoryNote);
        Assert.Contains(thread.Bubbles[0].Files, f => f.File.Name == "contract.txt");

        // The attachment comes out of the archive's blob, opened with Anna's key through the same Messenger opener.
        var messenger = new MessengerArchive(
            (path, token) => archive.Storage.ReadAsync(path, token),
            (documentId, token) => ArchiveDocuments.ReadAsync(archive, documentId, token),
            "anna@example.com");
        Assert.True(await messenger.DiscoverAsync());
        var session = new ChatSession(messenger, new ConversationKeyOpener(), messenger.Me, "anna@example.com");
        var message = Assert.Single((await session.MessagesAsync((await messenger.ConversationsAsync()).Items[0])).Messages);
        Assert.Equal(fileBytes, await session.OpenFileAsync(message, 0));
    }

    [Fact]
    public async Task Initializing_an_archive_window_admits_its_audience_and_offers_the_messages_tab()
    {
        var (zip, _, _, _) = BuildArchive();
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));
        var api = AlcifraApiClient.FromArchive(new OfflineResponder(archive));
        var keyEnvelope = ConversationKeys.SealTo(ConversationKeys.NewKey(), [_anna]);
        var audience = EnvelopeOpener.SelfAddressed(EnvelopeRecipients.Of(keyEnvelope));
        var vm = new MainWindowViewModel();

        await vm.InitializeArchiveAsync(api, "Offline copy", archive, "anna@example.com", audience);

        var admitted = await EnvelopeOpener.SignedIn(CancellationToken.None);
        Assert.NotNull(admitted.Keys);
        Assert.Contains(admitted.Keys!, k => k.Issuer == EnrolledKey.Of(_anna, "Anna's key").Issuer && k.Serial == EnrolledKey.Of(_anna, "Anna's key").Serial);
        await Eventually(() => vm.MessagesTab.IsOffered);
        Assert.True(vm.MessagesTab.IsOfflineCopy);
        Assert.False(vm.MessagesTab.CanWrite);
    }

    [Fact]
    public async Task The_exporting_caller_is_named_from_the_principals_or_the_message_members()
    {
        var (zip, _, _, _) = BuildArchive(includePrincipals: false);
        var archive = await OfflineArchive.OpenAsync(new ZipArchiveStorage(zip));
        var (withPrincipalsZip, _, _, _) = BuildArchive();
        var withPrincipals = await OfflineArchive.OpenAsync(new ZipArchiveStorage(withPrincipalsZip));

        Assert.Equal("anna@example.com", await ArchiveOpener.CallerEmailAsync(withPrincipals, "Anna", CancellationToken.None));
        Assert.Equal("anna@example.com", await ArchiveOpener.CallerEmailAsync(archive, "Anna", CancellationToken.None));
        Assert.Equal(string.Empty, await ArchiveOpener.CallerEmailAsync(archive, "Nobody", CancellationToken.None));
    }

    private (byte[] Zip, Guid ConversationId, Guid AttachmentId, byte[] FileBytes) BuildArchive(bool includePrincipals = true)
    {
        var conversationId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var attachmentId = Guid.NewGuid();
        var rootId = Guid.NewGuid();
        var key = ConversationKeys.NewKey();
        var sealedKey = ConversationKeys.SealTo(key, [_anna]);
        var fileBytes = Encoding.UTF8.GetBytes("The contract, from the archive.");
        var sealedFile = ConversationKeys.SealTo(fileBytes, [_anna]);
        var blobRef = Convert.ToHexStringLower(SHA256.HashData(sealedFile));
        var sentAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        var body = Encoding.UTF8.GetBytes("""{"text":"Hello from the copy","name":"contract.txt","type":"text/plain"}""");
        var ciphertext = MessageFormat.Seal(key, new MessageContext(conversationId, 1, messageId, _tomId), body);

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string text)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }

            Put("manifest.json", JsonSerializer.Serialize(new
            {
                formatVersion = 2,
                offline = true,
                exportedAt = DateTimeOffset.UtcNow,
                root = new { documentId = rootId, name = "Offline copy" },
            }));
            if (includePrincipals)
            {
                Put("principals/principals.json", JsonSerializer.Serialize(new
                {
                    users = new[]
                    {
                        new { id = _annaId, email = "anna@example.com", displayName = "Anna", isActive = true },
                        new { id = _tomId, email = "tom@example.com", displayName = "Tom", isActive = true },
                    },
                    serviceAccounts = Array.Empty<object>(),
                    groups = Array.Empty<object>(),
                    memberships = Array.Empty<object>(),
                }));
            }

            Put("tree/documents.jsonl", JsonSerializer.Serialize(new { id = attachmentId, parentId = rootId, name = "contract.txt", createdAt = sentAt }) + "\n");
            Put("tree/versions.jsonl", JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid(),
                documentId = attachmentId,
                versionNumber = 1,
                documentDate = "2026-12-01",
                filedAt = sentAt,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(fileBytes)),
                blobRef,
                fileExtension = ".txt",
            }) + "\n");
            using (var blob = zip.CreateEntry($"blobs/{blobRef}").Open())
            {
                blob.Write(sealedFile);
            }

            Put("messages/index.jsonl", JsonSerializer.Serialize(new
            {
                id = conversationId,
                isDirect = false,
                name = "Crew",
                epoch = 1,
                sealedUnder = conversationId,
                hasLeft = false,
                members = new[]
                {
                    new { userId = _annaId, displayName = "Anna", email = "anna@example.com", isAdmin = true },
                    new { userId = _tomId, displayName = "Tom", email = "tom@example.com", isAdmin = false },
                },
            }) + "\n");
            Put($"messages/{conversationId}/keys.json", JsonSerializer.Serialize(new
            {
                conversationId,
                keys = new[] { new { epoch = 1, wrappedKey = Convert.ToBase64String(sealedKey) } },
            }));
            Put($"messages/{conversationId}/messages.jsonl", JsonSerializer.Serialize(new
            {
                id = messageId,
                epoch = 1,
                senderUserId = _tomId,
                sentAt,
                ciphertext = Convert.ToBase64String(ciphertext),
                files = new[] { attachmentId },
            }) + "\n");
        }

        return (buffer.ToArray(), conversationId, attachmentId, fileBytes);
    }

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.True(condition(), "The expected state did not arrive.");
    }

    private static X509Certificate2 NewCertificate(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}-{Guid.NewGuid():N}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }
}
