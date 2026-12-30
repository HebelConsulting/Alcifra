using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Domain.Masks;

namespace Alcifra.UnitTests.ApiClient;

// The offline responder's own guarantees (#1697), without a server: a blob is served only when it is what its name
// says; it answers reads only; the archive's field types map to the domain's names; a directory archive cannot be led
// outside its directory. Parity with the server is OfflineResponderParityTests (desktop suite).
public sealed class OfflineResponderTests
{
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly Guid Document = Guid.NewGuid();

    private static byte[] Archive(byte[] content, byte[]? storedAs = null)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Root, name = "Archive" } }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, parentId = (Guid?)null, name = "Archive" }),
                JsonSerializer.Serialize(new { id = Document, parentId = Root, name = "Report" })));
            Entry("tree/versions.jsonl", JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid(),
                documentId = Document,
                versionNumber = 1,
                documentDate = "2026-10-13",
                filedAt = DateTimeOffset.UtcNow,
                sha256 = sha,
                blobRef = sha,
                fileExtension = ".txt",
            }));
            using var blob = zip.CreateEntry($"blobs/{sha}").Open();
            blob.Write(storedAs ?? content);
        }

        return buffer.ToArray();
    }

    private static async Task<HttpClient> ClientAsync(byte[] zip) =>
        new(new OfflineResponder(await OfflineArchive.OpenAsync(new ZipArchiveStorage(zip)))) { BaseAddress = new Uri(OfflineAddress.Root) };

    private static string BlobOf(byte[] content) => $"offline/blobs/{Convert.ToHexStringLower(SHA256.HashData(content))}.txt";

    [Fact]
    public async Task A_blob_that_is_what_its_name_says_is_served()
    {
        var content = Encoding.UTF8.GetBytes("the report");

        using var response = await (await ClientAsync(Archive(content))).GetAsync(BlobOf(content));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(content, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_damaged_blob_is_refused_by_name_and_never_served()
    {
        var content = Encoding.UTF8.GetBytes("the report");

        using var response = await (await ClientAsync(Archive(content, storedAs: Encoding.UTF8.GetBytes("tampered")))).GetAsync(BlobOf(content));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("OFFLINE_BLOB_CORRUPT", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_copy_answers_whoami_with_no_system_rights()
    {
        // The phone's ⋮ menu reads the session's rights through WhoAmIClient (ItemActions.RightsAsync): the root
        // advertised no `whoami` rel, so the read threw InvalidOperationException and the folder view said "The
        // server cannot be reached." above a list that HAD loaded (owner's walk, 2026-12-03). Nothing is written
        // offline, so every right is false and no user is named.
        var core = ApiCore.FromArchive(new OfflineResponder(await OfflineArchive.OpenAsync(new ZipArchiveStorage(Archive([1])))));

        var who = await new WhoAmIClient(core).GetAsync();

        Assert.Null(who.UserId);
        Assert.False(who.IsTenantAdmin);
        Assert.False(who.CanLegalHold);
        Assert.False(who.CanOverrideCheckout);
        Assert.False(who.CanExport);
        Assert.False(who.CanManageMailRouting);
    }

    [Fact]
    public async Task An_export_keeps_no_notifications_and_offers_no_bell()
    {
        var root = await (await ClientAsync(Archive([1]))).GetFromJsonAsync<JsonElement>("api");

        Assert.DoesNotContain("notifications", root.GetProperty("links").EnumerateArray().Select(l => l.GetProperty("rel").GetString()));
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task It_answers_reads_only(string method)
    {
        using var response = await (await ClientAsync(Archive([1]))).SendAsync(new HttpRequestMessage(new HttpMethod(method), $"offline/documents/{Document}"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task Index_data_and_chat_read_as_the_server_answers_them()
    {
        var maskVersion = Guid.NewGuid();
        var amount = Guid.NewGuid();
        var tags = Guid.NewGuid();
        var anna = Guid.NewGuid();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { root = new { documentId = Root, name = "Archive" } }));
            Entry("masks/masks.json", JsonSerializer.Serialize(new[]
            {
                new
                {
                    maskId = Guid.NewGuid(),
                    version = new { maskVersionId = maskVersion, name = "Invoice" },
                    fields = new[] { new { fieldDefinitionId = amount, name = "Amount", dataType = 1 }, new { fieldDefinitionId = tags, name = "Tags", dataType = 6 } },
                },
            }));
            Entry("principals/principals.json", JsonSerializer.Serialize(new { users = new[] { new { id = anna, displayName = "Anna" } } }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, name = "Archive" }),
                JsonSerializer.Serialize(new { id = Document, parentId = Root, name = "Invoice 7", maskVersionId = maskVersion, createdByUserId = anna })));
            Entry("tree/index-data.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { documentId = Document, fieldDefinitionId = tags, value = "urgent", ordinal = 1 }),
                JsonSerializer.Serialize(new { documentId = Document, fieldDefinitionId = amount, value = "120.50", ordinal = 0 }),
                JsonSerializer.Serialize(new { documentId = Document, fieldDefinitionId = tags, value = "paid", ordinal = 0 })));
            Entry("tree/chat.jsonl", JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid(),
                documentId = Document,
                body = $"@[{anna}] please check",
                mentions = new[] { anna },
                createdByUserId = anna,
                createdAt = DateTimeOffset.UtcNow,
            }));
        }

        var client = await ClientAsync(buffer.ToArray());
        var fields = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}/index-data");
        Assert.Equal(
            [("Amount", "Number", "120.50"), ("Tags", "MultiSelect", "paid|urgent")],
            fields.GetProperty("fields").EnumerateArray().Select(f => (
                f.GetProperty("fieldName").GetString(), f.GetProperty("dataType").GetString(),
                string.Join('|', f.GetProperty("values").EnumerateArray().Select(v => v.GetString())))));

        // The mask row (Mobile #262): by the rel, as online, and only where the document wears one.
        static string? MaskHref(JsonElement resource) =>
            resource.GetProperty("links").EnumerateArray().Where(l => l.GetProperty("rel").GetString() == "mask").Select(l => l.GetProperty("href").GetString()).FirstOrDefault();
        var detail = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}");
        var mask = await client.GetFromJsonAsync<JsonElement>(MaskHref(detail)!.TrimStart('/'));
        Assert.Equal("Invoice", mask.GetProperty("name").GetString());
        Assert.Null(MaskHref(await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Root}")));

        var chat = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}/chat");
        var message = Assert.Single(chat.GetProperty("messages").EnumerateArray().ToList());
        Assert.Equal("Anna", message.GetProperty("authorName").GetString());
        Assert.Equal("Anna", Assert.Single(message.GetProperty("mentions").EnumerateArray().ToList()).GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Annotations_list_read_only_with_their_author_and_reading_order()
    {
        // #2785: annotations are exported and kept per version, and the copy serves them READ-ONLY — the same list
        // shape the server answers (DocumentAnnotationsController), every write capability off, no self on a row.
        var version = Guid.NewGuid();
        var anna = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { root = new { documentId = Root, name = "Archive" } }));
            Entry("principals/principals.json", JsonSerializer.Serialize(new { users = new[] { new { id = anna, displayName = "Anna" } } }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, name = "Archive" }),
                JsonSerializer.Serialize(new { id = Document, parentId = Root, name = "Report" })));
            Entry("tree/versions.jsonl", JsonSerializer.Serialize(new
            {
                id = version,
                documentId = Document,
                versionNumber = 1,
                documentDate = "2026-12-13",
                filedAt = DateTimeOffset.UtcNow,
                sha256 = new string('a', 64),
                blobRef = new string('a', 64),
                fileExtension = ".pdf",
            }));
            // Written out of page order on purpose: the copy answers in reading order, as the server lists them.
            Entry("tree/annotations.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new
                {
                    id = second,
                    documentId = Document,
                    documentVersionId = version,
                    pageIndex = 2,
                    kind = 0,
                    positionX = 0.5,
                    positionY = 0.5,
                    text = "later page",
                    color = "#FFEB3B",
                    createdByUserId = anna,
                    createdAt = DateTimeOffset.UtcNow.AddMinutes(-1),
                }),
                JsonSerializer.Serialize(new
                {
                    id = first,
                    documentId = Document,
                    documentVersionId = version,
                    pageIndex = 0,
                    kind = 1,
                    positionX = 0.1,
                    positionY = 0.2,
                    width = 0.3,
                    height = 0.05,
                    text = "highlight",
                    color = "#00FF00",
                    createdByUserId = anna,
                    createdAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                })));
        }

        var client = await ClientAsync(buffer.ToArray());
        var versions = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}/versions");
        var annotationsHref = versions.GetProperty("versions")[0].GetProperty("links").EnumerateArray()
            .Single(l => l.GetProperty("rel").GetString() == "annotations").GetProperty("href").GetString()!;

        var list = await client.GetFromJsonAsync<JsonElement>(annotationsHref.TrimStart('/'));
        var rows = list.GetProperty("annotations").EnumerateArray().ToList();
        Assert.Equal([first, second], rows.Select(r => r.GetProperty("id").GetGuid()));
        Assert.Equal([0, 2], rows.Select(r => r.GetProperty("pageIndex").GetInt32()));
        Assert.All(rows, r =>
        {
            Assert.False(r.GetProperty("canEdit").GetBoolean());
            Assert.False(r.GetProperty("canDelete").GetBoolean());
            Assert.Equal(string.Empty, r.GetProperty("etag").GetString());
            Assert.Equal("Anna", r.GetProperty("authorName").GetString());
        });
        Assert.Equal(0.3, rows[0].GetProperty("width").GetDouble());
        Assert.False(list.GetProperty("canCreate").GetBoolean());
        Assert.False(list.GetProperty("canEditContent").GetBoolean());

        // A version the copy does not hold answers not-found rather than an empty list (a door that is not there).
        using var missing = await client.GetAsync($"offline/documents/{Document}/versions/{Guid.NewGuid()}/annotations");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task An_editable_copy_offers_annotations_only_on_native_originals()
    {
        // ADR 1268: annotations apply only to PDF and image originals. On a converted preview (.docx) an editable
        // copy refuses new marks and lists its existing marks read-only, still deletable by the caller entitled to.
        var pdfDoc = Guid.NewGuid();
        var convertedDoc = Guid.NewGuid();
        var pdfVersion = Guid.NewGuid();
        var convertedVersion = Guid.NewGuid();
        var pdfAnnotation = Guid.NewGuid();
        var convertedAnnotation = Guid.NewGuid();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { root = new { documentId = Root, name = "Archive" } }));
            Entry("principals/principals.json", JsonSerializer.Serialize(new { users = Array.Empty<object>(), serviceAccounts = Array.Empty<object>(), groups = Array.Empty<object>() }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, name = "Archive" }),
                JsonSerializer.Serialize(new { id = pdfDoc, parentId = Root, name = "Spec.pdf" }),
                JsonSerializer.Serialize(new { id = convertedDoc, parentId = Root, name = "Notes.docx" })));
            Entry("tree/versions.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = pdfVersion, documentId = pdfDoc, versionNumber = 1, filedAt = DateTimeOffset.UtcNow, sha256 = new string('a', 64), blobRef = new string('a', 64), fileExtension = ".pdf" }),
                JsonSerializer.Serialize(new { id = convertedVersion, documentId = convertedDoc, versionNumber = 1, filedAt = DateTimeOffset.UtcNow, sha256 = new string('b', 64), blobRef = new string('b', 64), fileExtension = ".docx" })));
            Entry("tree/annotations.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = pdfAnnotation, documentId = pdfDoc, documentVersionId = pdfVersion, pageIndex = 0, kind = 0, positionX = 0.1, positionY = 0.2, text = "on pdf", color = "#FFEB3B", createdAt = DateTimeOffset.UtcNow }),
                JsonSerializer.Serialize(new { id = convertedAnnotation, documentId = convertedDoc, documentVersionId = convertedVersion, pageIndex = 0, kind = 0, positionX = 0.1, positionY = 0.2, text = "on docx", color = "#FFEB3B", createdAt = DateTimeOffset.UtcNow })));
            Entry("sync/capabilities.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { documentId = pdfDoc, canSee = true, canReadContent = true, canAnnotate = true, canEditContent = true }),
                JsonSerializer.Serialize(new { documentId = convertedDoc, canSee = true, canReadContent = true, canAnnotate = true, canEditContent = true })));
        }

        using var client = new HttpClient(new OfflineResponder(await OfflineArchive.OpenAsync(new ZipArchiveStorage(buffer.ToArray())), editable: true))
        {
            BaseAddress = new Uri(OfflineAddress.Root),
        };

        var pdf = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{pdfDoc}/versions/{pdfVersion}/annotations");
        Assert.True(pdf.GetProperty("canCreate").GetBoolean());
        var pdfRow = Assert.Single(pdf.GetProperty("annotations").EnumerateArray());
        Assert.True(pdfRow.GetProperty("canEdit").GetBoolean());
        Assert.True(pdfRow.GetProperty("canDelete").GetBoolean());

        var converted = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{convertedDoc}/versions/{convertedVersion}/annotations");
        Assert.False(converted.GetProperty("canCreate").GetBoolean());
        var convertedRow = Assert.Single(converted.GetProperty("annotations").EnumerateArray());
        Assert.False(convertedRow.GetProperty("canEdit").GetBoolean());
        Assert.True(convertedRow.GetProperty("canDelete").GetBoolean());
    }

    [Fact]
    public async Task Create_kinds_and_chat_editing_are_answered_online_equivalents()
    {
        var caller = Guid.NewGuid();
        var other = Guid.NewGuid();
        var maskId = Guid.NewGuid();
        var maskVersion = Guid.NewGuid();
        var requiredField = Guid.NewGuid();
        var ownMessage = Guid.NewGuid();
        var otherMessage = Guid.NewGuid();
        var systemMessage = Guid.NewGuid();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }

            Entry("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Root, name = "Archive" } }));
            Entry("sync/source.json", JsonSerializer.Serialize(new { apiRoot = "https://api.test", tenantId = Guid.NewGuid(), userId = caller }));
            Entry("masks/masks.json", JsonSerializer.Serialize(new[]
            {
                new { maskId, version = new { maskVersionId = maskVersion, name = "Case", versionNumber = 1 }, fields = new[] { new { fieldDefinitionId = requiredField, name = "Case number", dataType = 0 } } },
            }));
            Entry("principals/principals.json", JsonSerializer.Serialize(new
            {
                users = new[] { new { id = caller, displayName = "Me" }, new { id = other, displayName = "Other" } },
                serviceAccounts = Array.Empty<object>(),
                groups = Array.Empty<object>(),
            }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, name = "Archive" }),
                JsonSerializer.Serialize(new { id = Document, parentId = Root, name = "Case", maskVersionId = maskVersion })));
            Entry("sync/capabilities.jsonl", JsonSerializer.Serialize(new { documentId = Root, canSee = true, canCreateSubItems = true }));
            Entry("sync/create-kinds.jsonl", JsonSerializer.Serialize(new
            {
                documentId = Root,
                kinds = new[]
                {
                    new
                    {
                        maskId,
                        maskVersionId = maskVersion,
                        name = "Case",
                        folder = true,
                        prompt = "name",
                        folderMask = "folder",
                        requiredFields = new[] { "Case number" },
                        fields = new[]
                        {
                            new
                            {
                                id = requiredField,
                                name = "Case number",
                                dataType = "Text",
                                isRequired = true,
                                isList = false,
                                formatPattern = (string?)null,
                                maxTextLength = (int?)null,
                                minValue = (string?)null,
                                maxValue = (string?)null,
                            },
                        },
                    },
                },
            }));
            Entry("tree/chat.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = ownMessage, documentId = Document, body = "mine", authorName = "Me", createdAt = "2026-01-01T00:00:00Z", createdByUserId = caller, editedAt = "2026-01-01T01:00:00Z" }),
                JsonSerializer.Serialize(new { id = otherMessage, documentId = Document, body = "theirs", authorName = "Other", createdAt = "2026-01-01T00:01:00Z", createdByUserId = other, editedAt = (DateTimeOffset?)null }),
                JsonSerializer.Serialize(new { id = systemMessage, documentId = Document, body = "system", authorName = "Me", createdAt = "2026-01-01T00:02:00Z", createdByUserId = caller, kind = 1 })));
        }

        using var client = new HttpClient(new OfflineResponder(await OfflineArchive.OpenAsync(new ZipArchiveStorage(buffer.ToArray())), editable: true))
        {
            BaseAddress = new Uri(OfflineAddress.Root),
        };

        var root = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Root}");
        var admitted = Assert.Single(root.GetProperty("admits").EnumerateArray());
        Assert.Equal(maskId, admitted.GetProperty("maskId").GetGuid());
        Assert.Equal(maskVersion, admitted.GetProperty("maskVersionId").GetGuid());
        Assert.Equal($"/offline/masks/{maskVersion}", admitted.GetProperty("maskHref").GetString());
        Assert.Equal(["Case number"], admitted.GetProperty("requiredFields").EnumerateArray().Select(f => f.GetString()).ToList());

        var definition = await client.GetFromJsonAsync<JsonElement>($"offline/masks/{maskVersion}");
        var field = Assert.Single(definition.GetProperty("fields").EnumerateArray());
        Assert.Equal(requiredField, field.GetProperty("id").GetGuid());
        Assert.True(field.GetProperty("isRequired").GetBoolean());

        var chat = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}/chat");
        var messages = chat.GetProperty("messages").EnumerateArray().ToDictionary(m => m.GetProperty("id").GetGuid());
        Assert.True(messages[ownMessage].GetProperty("canEdit").GetBoolean());
        Assert.Equal(DateTimeOffset.Parse("2026-01-01T01:00:00Z"), messages[ownMessage].GetProperty("editedAt").GetDateTimeOffset());
        Assert.False(messages[otherMessage].GetProperty("canEdit").GetBoolean());
        Assert.False(messages[systemMessage].GetProperty("canEdit").GetBoolean());
    }

    [Fact]
    public async Task Message_Object_documents_stay_out_of_offline_browse_search_and_child_counts()
    {
        var folder = Guid.NewGuid();
        var messageObject = Guid.NewGuid();
        var report = Guid.NewGuid();
        var messageMask = Guid.NewGuid();
        var reportMask = Guid.NewGuid();
        var messageSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("sealed")));
        var reportSha = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("report")));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Entry(string path, string text) { using var w = new StreamWriter(zip.CreateEntry(path).Open()); w.Write(text); }
            void Blob(string sha, string text) { using var w = zip.CreateEntry($"blobs/{sha}").Open(); w.Write(Encoding.UTF8.GetBytes(text)); }

            Entry("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, root = new { documentId = Root, name = "Archive" } }));
            Entry("masks/masks.json", JsonSerializer.Serialize(new[]
            {
                new { maskId = Guid.NewGuid(), version = new { maskVersionId = messageMask, name = "Message Object" }, fields = Array.Empty<object>() },
                new { maskId = Guid.NewGuid(), version = new { maskVersionId = reportMask, name = "Report" }, fields = Array.Empty<object>() },
            }));
            Entry("tree/documents.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Root, name = "Archive" }),
                JsonSerializer.Serialize(new { id = folder, parentId = Root, name = "Messages" }),
                JsonSerializer.Serialize(new { id = messageObject, parentId = folder, name = "Stray attachment", maskVersionId = messageMask }),
                JsonSerializer.Serialize(new { id = report, parentId = Root, name = "Report", maskVersionId = reportMask })));
            Entry("tree/versions.jsonl", string.Join('\n',
                JsonSerializer.Serialize(new { id = Guid.NewGuid(), documentId = messageObject, versionNumber = 1, filedAt = DateTimeOffset.UtcNow, sha256 = messageSha, blobRef = messageSha, fileExtension = ".p7m" }),
                JsonSerializer.Serialize(new { id = Guid.NewGuid(), documentId = report, versionNumber = 1, filedAt = DateTimeOffset.UtcNow, sha256 = reportSha, blobRef = reportSha, fileExtension = ".txt" })));
            Blob(messageSha, "sealed");
            Blob(reportSha, "report");
        }

        var client = await ClientAsync(buffer.ToArray());

        var rootChildren = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Root}/children");
        var rootRows = rootChildren.GetProperty("children").EnumerateArray().ToList();
        Assert.Equal(["Messages", "Report"], rootRows.Select(r => r.GetProperty("name").GetString()));
        var messagesRow = Assert.Single(rootRows, r => r.GetProperty("name").GetString() == "Messages");
        Assert.False(messagesRow.GetProperty("hasChildren").GetBoolean());   // its only child is a Message Object

        var folderChildren = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{folder}/children");
        Assert.Empty(folderChildren.GetProperty("children").EnumerateArray());

        var search = await client.GetFromJsonAsync<JsonElement>("offline/search?q=Stray");
        Assert.Empty(search.GetProperty("results").EnumerateArray());

        var reportSearch = await client.GetFromJsonAsync<JsonElement>("offline/search?q=Report");
        Assert.Equal("Report", Assert.Single(reportSearch.GetProperty("results").EnumerateArray()).GetProperty("name").GetString());
    }

    [Fact]
    public async Task Updating_the_archive_changes_what_the_responder_answers()
    {
        var first = await OfflineArchive.OpenAsync(new ZipArchiveStorage(TestExports.Build(Document,
            TestExports.Folder(Root, null, "Archive"), TestExports.Document(Document, Root, "Report", Encoding.UTF8.GetBytes("v1")))));
        var second = await OfflineArchive.OpenAsync(new ZipArchiveStorage(TestExports.Build(Document,
            TestExports.Folder(Root, null, "Archive"), TestExports.Document(Document, Root, "Report revised", Encoding.UTF8.GetBytes("v1")))));
        var responder = new OfflineResponder(first, editable: true);
        using var client = new HttpClient(responder) { BaseAddress = new Uri(OfflineAddress.Root) };

        var before = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}");
        Assert.Equal("Report", before.GetProperty("name").GetString());

        responder.UpdateArchive(second);

        var after = await client.GetFromJsonAsync<JsonElement>($"offline/documents/{Document}");
        Assert.Equal("Report revised", after.GetProperty("name").GetString());
    }

    [Fact]
    public void The_archives_field_types_are_the_domains_names_in_its_order() =>
        Assert.Equal(Enum.GetNames<FieldDataType>(), OfflineArchiveFieldTypes.Names);

    [Fact]
    public async Task A_directory_archive_reads_nothing_outside_its_directory()
    {
        var directory = Directory.CreateTempSubdirectory("offline-archive-").FullName;
        var outside = Path.Combine(Path.GetDirectoryName(directory)!, $"secret-{Guid.NewGuid():N}");
        File.WriteAllText(outside, "not the archive's");
        try
        {
            var storage = new DirectoryArchiveStorage(directory);
            Assert.Null(await storage.ReadAsync($"../{Path.GetFileName(outside)}"));
        }
        finally
        {
            File.Delete(outside);
            Directory.Delete(directory, recursive: true);
        }
    }
}
