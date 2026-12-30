using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using MimeKit;
using MimeKit.Cryptography;

namespace Alcifra.UnitTests;

/// <summary>
/// Offline exports as the server writes them (core ADR 0927, the export layout of ADR 0347), small enough to build in a
/// test: a root, documents and folders, one version with content per document.
/// </summary>
internal static class TestExports
{
    public sealed record Entry(Guid Id, Guid? ParentId, string Name, byte[]? Content = null, string? MaskName = null);

    public static Entry Folder(Guid id, Guid? parentId, string name, string? maskName = null) => new(id, parentId, name, null, maskName);

    public static Entry Document(Guid id, Guid parentId, string name, byte[] content) => new(id, parentId, name, content);

    public static byte[] Build(Guid anchor, params Entry[] entries) => Build(anchor, sealedTo: null, chat: null, entries);

    /// <summary>
    /// An export whose index data and chat travel sealed (core ADR 0928) when <paramref name="sealedTo"/> is given: one
    /// S/MIME artefact, <c>tree/sealed.p7m</c>, holding both files, with <paramref name="chat"/> as the chat's one row.
    /// </summary>
    public static byte[] Build(Guid anchor, X509Certificate2? sealedTo, string? chat, params Entry[] entries) =>
        Build(anchor, sealedTo, chat, contentTo: null, resealable: false, entries);

    /// <summary>
    /// A strict tenant's export (core ADR 0928) when <paramref name="contentTo"/> is given: each document's content as
    /// the S/MIME envelope to that certificate, the version naming the envelope; <paramref name="resealable"/> is the
    /// manifest's "the device may open it once per session" (ADR 0929).
    /// </summary>
    public static byte[] Build(Guid anchor, X509Certificate2? sealedTo, string? chat, X509Certificate2? contentTo, bool resealable, params Entry[] entries) =>
        Build(anchor, sealedTo, chat, annotations: null, contentTo, resealable, entries);

    /// <summary>
    /// As above, and the sealed part also carries <paramref name="annotations"/> as one row (#2785): the text pinned to
    /// a page is as much content as the chat beside it, and the cache's sweep tests need it inside the envelope.
    /// </summary>
    public static byte[] Build(Guid anchor, X509Certificate2? sealedTo, string? chat, string? annotations, X509Certificate2? contentTo,
        bool resealable, params Entry[] entries)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Write(string path, string text)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }

            var masks = entries.Where(e => e.MaskName is not null).ToDictionary(e => e.Id, e => Guid.NewGuid());
            Write("manifest.json", JsonSerializer.Serialize(new { formatVersion = 2, offline = true, envelopes = contentTo is not null, contentResealableOnDevice = resealable, exportedAt = DateTimeOffset.UtcNow, root = new { documentId = anchor, name = entries.First(e => e.Id == anchor).Name } }));
            Write("masks/masks.json", JsonSerializer.Serialize(entries.Where(e => masks.ContainsKey(e.Id)).Select(e => new
            {
                maskId = Guid.NewGuid(),
                wellKnown = false,
                version = new { maskVersionId = masks[e.Id], name = e.MaskName, versionNumber = 1 },
                fields = Array.Empty<object>(),
            })));
            Write("principals/principals.json", JsonSerializer.Serialize(new { users = Array.Empty<object>(), serviceAccounts = Array.Empty<object>(), groups = Array.Empty<object>(), memberships = Array.Empty<object>() }));
            Write("tree/documents.jsonl", string.Join('\n', entries.Select(e => JsonSerializer.Serialize(new
            {
                id = e.Id,
                parentId = e.ParentId,
                name = e.Name,
                maskVersionId = masks.TryGetValue(e.Id, out var m) ? m : (Guid?)null,
                createdAt = DateTimeOffset.UtcNow,
            }))));
            var versions = new List<string>();
            var versionIds = new Dictionary<Guid, Guid>();
            foreach (var e in entries.Where(e => e.Content is not null))
            {
                var sha = Convert.ToHexStringLower(SHA256.HashData(e.Content!));
                var stored = contentTo is null ? e.Content! : Envelope(e.Content!, "text/plain", contentTo);
                var blobRef = Convert.ToHexStringLower(SHA256.HashData(stored));
                var versionId = Guid.NewGuid();
                versionIds[e.Id] = versionId;
                versions.Add(JsonSerializer.Serialize(new { id = versionId, documentId = e.Id, versionNumber = 1, documentDate = "2026-10-14", filedAt = DateTimeOffset.UtcNow, sha256 = sha, fileExtension = ".txt", blobRef, contentType = contentTo is null ? null : "application/pkcs7-mime" }));
                using var blob = zip.CreateEntry($"blobs/{blobRef}").Open();
                blob.Write(stored);
            }

            Write("tree/versions.jsonl", string.Join('\n', versions));
            if (sealedTo is not null)
            {
                var files = new Dictionary<string, string>
                {
                    ["tree/index-data.jsonl"] = string.Empty,
                    ["tree/chat.jsonl"] = JsonSerializer.Serialize(new { id = Guid.NewGuid(), documentId = anchor, body = chat, createdAt = DateTimeOffset.UtcNow }),
                };
                if (annotations is not null)
                {
                    files["tree/annotations.jsonl"] = JsonSerializer.Serialize(new
                    {
                        id = Guid.NewGuid(),
                        documentId = anchor,
                        // Anchored to the anchor document's real version: the copy lists annotations BY VERSION (#2785).
                        documentVersionId = versionIds[anchor],
                        pageIndex = 0,
                        kind = 0,
                        positionX = 0.1,
                        positionY = 0.1,
                        text = annotations,
                        color = "#FFEB3B",
                        createdAt = DateTimeOffset.UtcNow,
                    });
                }

                using var stream = zip.CreateEntry("tree/sealed.p7m").Open();
                stream.Write(Envelope(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(files)), "application/json", sealedTo));
            }
        }

        return output.ToArray();
    }


    /// <summary>
    /// Adds the write-back preparation (ADR 1230) to an export: every document and folder carries the caller's full
    /// capability snapshot and an empty tag file, so the offline edit session can open it against a working store.
    /// </summary>
    public static byte[] WithCapabilities(byte[] export)
    {
        using var buffer = new MemoryStream();
        buffer.Write(export);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            var documents = new List<Guid>();
            var versions = new Dictionary<Guid, List<(Guid Id, int Number, string Sha256)>>();
            using (var stream = zip.GetEntry("tree/documents.jsonl")?.Open())
            {
                if (stream is not null)
                {
                    using var reader = new StreamReader(stream);
                    foreach (var line in reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        using var doc = JsonDocument.Parse(line);
                        if (doc.RootElement.TryGetProperty("id", out var id) && id.TryGetGuid(out var documentId))
                        {
                            documents.Add(documentId);
                        }
                    }
                }
            }

            using (var stream = zip.GetEntry("tree/versions.jsonl")?.Open())
            {
                if (stream is not null)
                {
                    using var reader = new StreamReader(stream);
                    foreach (var line in reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        using var row = JsonDocument.Parse(line);
                        var root = row.RootElement;
                        if (root.TryGetProperty("documentId", out var document) && document.TryGetGuid(out var documentId)
                            && root.TryGetProperty("id", out var version) && version.TryGetGuid(out var versionId))
                        {
                            if (!versions.TryGetValue(documentId, out var list))
                            {
                                versions[documentId] = list = [];
                            }

                            list.Add((versionId, root.TryGetProperty("versionNumber", out var number) && number.TryGetInt32(out var n) ? n : 0,
                                root.TryGetProperty("sha256", out var sha) ? sha.GetString() ?? string.Empty : string.Empty));
                        }
                    }
                }
            }

            void Put(string path, string text)
            {
                zip.GetEntry(path)?.Delete();
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }

            Put("sync/capabilities.jsonl", string.Concat(documents.Select(id => JsonSerializer.Serialize(new
            {
                documentId = id,
                canSee = true,
                canReadContent = true,
                canEditContent = true,
                canEditIndexData = true,
                canAnnotate = true,
                canDelete = true,
                canMove = true,
                canCreateSubItems = true,
                canCreateChildren = true,
                canManagePermissions = false,
            }) + "\n")));
            Put("sync/tags.jsonl", string.Concat(documents.Select(id =>
            {
                var list = versions.GetValueOrDefault(id) ?? [];
                var current = list.OrderByDescending(v => v.Number).FirstOrDefault();
                return JsonSerializer.Serialize(new
                {
                    documentId = id,
                    etag = $"\"etag-{id:N}\"",
                    currentVersionId = current.Id == Guid.Empty ? (Guid?)null : current.Id,
                    versions = list.Select(v => new { id = v.Id, versionNumber = v.Number, sha256 = v.Sha256 }).ToList(),
                }) + "\n";
            })));
            Put("sync/journal.jsonl", string.Empty);
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Adds one rendered preview page for <paramref name="documentId"/>'s version (core ADR 1205), as the phone's
    /// offline export carries it: the page bytes stored content-addressed and listed in <c>tree/previews.jsonl</c>.
    /// </summary>
    public static byte[] WithPreview(byte[] export, Guid documentId, byte[] preview, string fileExtension = ".pdf", string? contentType = null) =>
        AddPreview(export, documentId, preview, fileExtension, contentType);

    /// <summary>
    /// The same on a plaintext-refusing tenant: the page is enveloped to <paramref name="to"/> and its row records
    /// <c>application/pkcs7-mime</c>, exactly as the server writes it (core ADR 1205).
    /// </summary>
    public static byte[] WithSealedPreview(byte[] export, Guid documentId, byte[] plaintextPreview, string fileExtension, X509Certificate2 to) =>
        AddPreview(export, documentId, Envelope(plaintextPreview, "application/pdf", to), fileExtension, "application/pkcs7-mime");

    private static byte[] AddPreview(byte[] export, Guid documentId, byte[] preview, string fileExtension, string? contentType)
    {
        using var buffer = new MemoryStream();
        buffer.Write(export);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            string? ReadText(string path)
            {
                using var stream = zip.GetEntry(path)?.Open();
                if (stream is null)
                {
                    return null;
                }

                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }

            var version = (ReadText("tree/versions.jsonl") ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .First(v => v.GetProperty("documentId").GetGuid() == documentId);
            var versionId = version.GetProperty("id").GetGuid();
            var sha = Convert.ToHexStringLower(SHA256.HashData(preview));
            using (var blob = zip.CreateEntry($"blobs/{sha}").Open())
            {
                blob.Write(preview);
            }

            var lines = (ReadText("tree/previews.jsonl") ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries).Append(
                JsonSerializer.Serialize(new { versionId, page = 0, blobRef = sha, fileExtension, contentType })).ToList();
            zip.GetEntry("tree/previews.jsonl")?.Delete();
            using var previews = zip.CreateEntry("tree/previews.jsonl").Open();
            previews.Write(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// Adds one module section (ABI 2.6, #2646) under <paramref name="pathPrefix"/> to an offline export, recording it
    /// in <c>tree/module-sections.jsonl</c>; when <paramref name="sealedTo"/> is given each entry is S/MIME enveloped to
    /// that certificate and the row says <c>sealed: true</c>, as the core writes it on a plaintext-refusing tenant.
    /// </summary>
    public static byte[] WithModuleSection(byte[] export, string moduleId, string pathPrefix, IReadOnlyDictionary<string, byte[]> entries,
        X509Certificate2? sealedTo = null)
    {
        using var buffer = new MemoryStream();
        buffer.Write(export);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            string? ReadText(string path)
            {
                using var stream = zip.GetEntry(path)?.Open();
                if (stream is null)
                {
                    return null;
                }

                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }

            var prefix = pathPrefix.EndsWith('/') ? pathPrefix : $"{pathPrefix}/";
            long bytes = 0;
            foreach (var (relative, content) in entries)
            {
                bytes += content.LongLength;
                using var entry = zip.CreateEntry($"{prefix}{relative}").Open();
                entry.Write(sealedTo is null ? content : Envelope(content, "application/json", sealedTo));
            }

            var lines = (ReadText("tree/module-sections.jsonl") ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries).Append(
                JsonSerializer.Serialize(new { moduleId, pathPrefix = prefix, entries = entries.Count, bytes, failed = (string?)null, @sealed = sealedTo is not null })).ToList();
            zip.GetEntry("tree/module-sections.jsonl")?.Delete();
            using var stream = zip.CreateEntry("tree/module-sections.jsonl").Open();
            stream.Write(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
        }

        return buffer.ToArray();
    }

    /// <summary>
    /// The export with <c>tree/referenced.jsonl</c> naming <paramref name="broughtIn"/>: the documents a reference brought
    /// in (core ADR 0959), and their references as the offline export lists them.
    /// </summary>
    public static byte[] WithReferenced(byte[] export, IEnumerable<Guid> broughtIn, params (Guid Folder, Guid Target, string? Name, bool Accessible)[] references)
    {
        using var buffer = new MemoryStream();
        buffer.Write(export);
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Update, leaveOpen: true))
        {
            void Write(string path, string text)
            {
                using var stream = zip.CreateEntry(path).Open();
                stream.Write(Encoding.UTF8.GetBytes(text));
            }

            Write("tree/referenced.jsonl", string.Join('\n', broughtIn.Select(id => JsonSerializer.Serialize(new { documentId = id }))));
            Write("tree/references.jsonl", string.Join('\n', references.Select(r => JsonSerializer.Serialize(new
            {
                id = Guid.NewGuid(),
                parentFolderId = r.Folder,
                targetDocumentId = r.Target,
                createdAt = DateTimeOffset.UtcNow,
                targetAccessible = r.Accessible,
                targetName = r.Accessible ? r.Name : null,
                targetIsFolder = r.Accessible ? false : (bool?)null,
            }))));
        }

        return buffer.ToArray();
    }

    // The server's S/MIME shape: a message whose enveloped part holds the payload, sealed to one certificate.
    private static byte[] Envelope(byte[] payload, string contentType, X509Certificate2 to)
    {
        using var inner = new MemoryStream();
        new MimePart(ContentType.Parse(contentType)) { Content = new MimeContent(new MemoryStream(payload)), ContentTransferEncoding = ContentEncoding.Base64 }.WriteTo(inner);
        var cms = Alcifra.ApiClient.Offline.OfflineCacheLegacyCrypto.SealToCertificates(inner.ToArray(), [to]);
        using var output = new MemoryStream();
        new MimeMessage { Body = new ApplicationPkcs7Mime(SecureMimeType.EnvelopedData, new MemoryStream(cms)) }.WriteTo(output);
        return output.ToArray();
    }
}
