using System.Net;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;
using PdfSharp.Drawing;
using PdfSharp.Pdf;

namespace Alcifra.UnitTests;

/// <summary>
/// The <c>alcifra offline</c> command branch (ADR 1246) against real sealed archives and lazy caches: opening, editing,
/// listing changes, resuming, syncing and resolving all go through the shared offline sessions.
/// </summary>
[Collection("console")]
public sealed class CliOfflineCommandsTests
{
    private static void Ok(CliRun run) => Assert.True(run.Exit == 0, $"exit {run.Exit}\n{run.Combined}");

    [Fact]
    public async Task Sealed_archive_opens_records_every_v1_edit_lists_changes_and_resumes_pending_edits()
    {
        using var fixture = new CliOfflineFixture();
        var open = fixture.Run("offline", "open", fixture.RoadArchivePath, "--signing-key", fixture.SigningKeyPemPath);
        Assert.True(open.Exit == 0, open.Combined);
        Assert.Contains("Opened archive 'Road copy'", open.Error, StringComparison.Ordinal);
        Assert.True(File.Exists(CliOfflinePaths.WorkspaceFile));

        var content = fixture.ContentFile("note.txt", "written on the road");
        var folder = fixture.Run("offline", "folder", "--parent", fixture.FolderId.ToString(), "--name", "New road folder");
        Ok(folder);
        var folderId = Guid.Parse(Assert.Single(folder.OutLines));

        var document = fixture.Run("offline", "document", "--parent", folderId.ToString(), "--name", "Note.txt",
            "--file", content, "--mask-version", fixture.MaskVersionId.ToString(), "--comment", "road");
        Ok(document);
        var newDocId = Guid.Parse(Assert.Single(document.OutLines));

        var version = fixture.Run("offline", "version", "--document", newDocId.ToString(), "--file", content, "--comment", "v2", "--date", "2026-12-22", "--time", "09:50");
        Ok(version);
        Assert.NotEqual(Guid.Empty, Guid.Parse(Assert.Single(version.OutLines)));

        var rename = fixture.Run("offline", "rename", fixture.DocId.ToString(), "--name", "Road renamed");
        Ok(rename);

        var field = fixture.Run("offline", "field", "set", fixture.DocId.ToString(), "--field", "Case number", "--value", "C-2", "--value", "C-3");
        Ok(field);

        var tags = fixture.Run("offline", "tags", "set", fixture.DocId.ToString(), "--tag", "road-tag", "--tag", "urgent");
        Ok(tags);

        var chat = fixture.Run("offline", "chat", "add", "--document", fixture.DocId.ToString(), "--body", "Hello road");
        Ok(chat);
        Assert.NotEqual(Guid.Empty, Guid.Parse(Assert.Single(chat.OutLines)));

        var annotation = fixture.Run("offline", "annotation", "add", "--document", fixture.DocId.ToString(),
            "--version", fixture.VersionId.ToString(), "--page", "0", "--kind", "0", "--position-x", "0.2", "--position-y", "0.3", "--text", "Road note");
        Ok(annotation);
        Assert.NotEqual(Guid.Empty, Guid.Parse(Assert.Single(annotation.OutLines)));

        var annotationUpdate = fixture.Run("offline", "annotation", "update", "--document", fixture.DocId.ToString(),
            "--version", fixture.VersionId.ToString(), "--annotation", fixture.AnnotationId.ToString(),
            "--page", "0", "--kind", "0", "--position-x", "0.1", "--position-y", "0.2", "--text", "Edited note");
        Ok(annotationUpdate);

        var temporaryAnnotation = fixture.Run("offline", "annotation", "add", "--document", fixture.DocId.ToString(),
            "--version", fixture.VersionId.ToString(), "--page", "0", "--kind", "0", "--position-x", "0.4", "--position-y", "0.5", "--text", "Temporary");
        Ok(temporaryAnnotation);
        var temporaryId = Guid.Parse(Assert.Single(temporaryAnnotation.OutLines));
        Ok(fixture.Run("offline", "annotation", "delete", "--document", fixture.DocId.ToString(),
            "--version", fixture.VersionId.ToString(), "--annotation", temporaryId.ToString()));

        var referenceAdd = fixture.Run("offline", "reference", "add", "--folder", fixture.FolderId.ToString(), "--target", fixture.TargetDocId.ToString());
        Ok(referenceAdd);
        Assert.NotEqual(Guid.Empty, Guid.Parse(Assert.Single(referenceAdd.OutLines)));
        var referenceRemove = fixture.Run("offline", "reference", "remove", "--folder", fixture.FolderId.ToString(), "--reference", fixture.ReferenceId.ToString());
        Ok(referenceRemove);

        var move = fixture.Run("offline", "move", fixture.DocId.ToString(), "--parent", fixture.RootId.ToString());
        Ok(move);

        // Capability snapshot refuses a change the caller cannot make, with exit 4 rather than an unexpected error.
        var refusedRename = fixture.Run("offline", "rename", fixture.ReadOnlyDocId.ToString(), "--name", "Nope");
        Assert.Equal(4, refusedRename.Exit);
        Assert.Contains("does not allow", refusedRename.Error, StringComparison.OrdinalIgnoreCase);

        // The changes list is tab-separated data on stdout with old/new values and states.
        var changes = fixture.Run("offline", "changes");
        Ok(changes);
        var rows = changes.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).ToList();
        Assert.All(rows, cells => Assert.Equal(8, cells.Length));
        Assert.Contains(rows, cells => cells[3] == "Rename" && cells[4] == "Road renamed" && cells[5] == "Road document" && cells[6] == "Road renamed");
        Assert.Contains(rows, cells => cells[3] == "IndexFieldSet" && cells[5] == "A" && cells[6] == "C-2, C-3");
        Assert.Contains(rows, cells => cells[3] == "NewFolder" && cells[6] == "New road folder");
        Assert.Contains(rows, cells => cells[3] == "AnnotationUpdated" && cells[5] == "Base note" && cells[6] == "Edited note");
        Assert.Contains(rows, cells => cells[3] == "ChatMessageAdded" && cells[6] == "Hello road");
        Assert.Contains(rows, cells => cells[3] == "TagAdded" && cells[6] == "road-tag");
        Assert.Contains(rows, cells => cells[3] == "TagAdded" && cells[6] == "urgent");
        Assert.Contains(rows, cells => cells[3] == "Move" && cells[6] == "Repo");
        Assert.Contains(rows, cells => cells[3] == "NewDocument" && cells[6] == "Note.txt");
        Assert.Contains(rows, cells => cells[3] == "NewVersion" && cells[6].StartsWith(".txt ", StringComparison.Ordinal));
        Assert.All(rows, cells => Assert.Equal("pending", cells[2]));
        Assert.Contains("change(s):", changes.Error, StringComparison.Ordinal);

        // The base snapshot is untouched and every edit is in the sealed working store's journal.
        using (var workspace = await fixture.OpenWorkspaceAsync())
        {
            var baseDocuments = Encoding.UTF8.GetString((await workspace.Store.Base.ReadAsync("tree/documents.jsonl"))!);
            Assert.Contains("Road document", baseDocuments, StringComparison.Ordinal);
            Assert.DoesNotContain("Road renamed", baseDocuments, StringComparison.Ordinal);
            var journal = await workspace.Store.ReadJournalAsync();
            Assert.Equal(rows.Count, journal.Count);
            Assert.Contains(journal, e => e.Operation == SyncOperationKind.NewFolder && e.Target.DocumentId == folderId);
            Assert.Contains(journal, e => e.Operation == SyncOperationKind.NewDocument && e.Target.DocumentId == newDocId);
            Assert.Contains(journal, e => e.Operation == SyncOperationKind.NewVersion && e.Target.DocumentId == newDocId);
            Assert.DoesNotContain(journal, e => e.Target.AnnotationId == temporaryId);
        }

        // Opening the same archive again resumes the pending journal instead of replacing it.
        var reopened = fixture.Run("offline", "open", fixture.RoadArchivePath, "--signing-key", fixture.SigningKeyPemPath);
        Ok(reopened);
        Assert.Contains($"Resumed archive 'Road copy'", reopened.Error, StringComparison.Ordinal);
        Assert.Contains($"{rows.Count} pending change(s)", reopened.Error, StringComparison.Ordinal);
        var status = fixture.Run("offline", "status");
        Ok(status);
        Assert.Contains($"Pending changes: {rows.Count}", status.Error, StringComparison.Ordinal);

        var afterResume = fixture.Run("offline", "tags", "set", fixture.DocId.ToString(), "--tag", "later");
        Ok(afterResume);
        using (var workspace = await fixture.OpenWorkspaceAsync())
        {
            var journal = await workspace.Store.ReadJournalAsync();
            Assert.Contains(journal, e => e.Operation == SyncOperationKind.TagAdded && SyncJournal.PayloadOf<TagPayload>(e).Tag == "later");
        }
    }

    [Fact]
    public async Task Annotation_embed_flattens_the_versions_marks_into_a_new_version()
    {
        using var fixture = new CliOfflineFixture();
        Ok(fixture.Run("offline", "open", fixture.RoadArchivePath, "--signing-key", fixture.SigningKeyPemPath));
        var pdfPath = Path.Combine(fixture.TempDirectory, "marks.pdf");
        await File.WriteAllBytesAsync(pdfPath, MiniPdf());
        var embed = fixture.Run("offline", "annotation", "embed", "--document", fixture.DocId.ToString(),
            "--version", fixture.VersionId.ToString(), "--file", pdfPath, "--comment", "Marks embedded");
        Ok(embed);
        var versionId = Guid.Parse(Assert.Single(embed.OutLines));

        var entry = Assert.Single(await fixture.JournalAsync());
        Assert.Equal(SyncOperationKind.NewVersion, entry.Operation);
        Assert.Equal(fixture.DocId, entry.Target.DocumentId);
        Assert.Equal(versionId, entry.Target.VersionId);
        var payload = SyncJournal.PayloadOf<NewVersionPayload>(entry);
        Assert.Equal("Marks embedded", payload.Comment);
        Assert.Equal(".pdf", payload.FileExtension);
        using var workspace = await fixture.OpenWorkspaceAsync();
        var baked = await workspace.Store.ReadLocalBlobAsync(payload.Sha256);
        Assert.NotNull(baked);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(baked!, 0, 4));
        Assert.NotEqual(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(pdfPath))),
            payload.Sha256);
    }

    [Fact]
    public async Task Archive_signing_keys_fetched_while_signed_in_let_a_later_offline_open_verify_the_cover()
    {
        using var fixture = new CliOfflineFixture();
        OfflineCliHost.CoreFactory = (_, _) => fixture.Core(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api")
            {
                return Task.FromResult(CliOfflineFixture.Json("""{"links":[{"rel":"archiveSigningKeys","href":"/api/archive-signing-keys","method":"GET"}]}"""));
            }

            if (request.Method == HttpMethod.Get && path == "/api/archive-signing-keys")
            {
                return Task.FromResult(CliOfflineFixture.Json(JsonSerializer.Serialize(
                    new { certificates = new[] { fixture.Signing.ExportCertificatePem() } })));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var online = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "open", fixture.RoadArchivePath);
        Ok(online);
        Assert.Single(CliArchiveTrust.LoadKeys(fixture.ApiRoot));

        // Offline, with no session and no --signing-key, the cached installation keys still verify the cover.
        var offline = fixture.Run("offline", "open", fixture.RoadArchivePath);
        Ok(offline);
        Assert.Contains("archive 'Road copy'", offline.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Lazy_cache_opens_by_name_and_directory_resumes_pending_edits_and_promotes_a_refreshed_snapshot()
    {
        using var fixture = new CliOfflineFixture();
        var directory = fixture.CreateLazyCache(anchorName: "Repo");

        var open = fixture.Run("offline", "open", "--cache", "Repo");
        Assert.True(open.Exit == 0, open.Combined);
        Assert.Contains("Opened offline cache 'Repo'", open.Error, StringComparison.Ordinal);
        var state = OfflineWorkspaceState.Load();
        Assert.Equal(OfflineWorkspaceState.LazyCacheKind, state.Kind);
        Assert.Equal(fixture.ApiRoot, state.ApiRoot);
        Assert.Equal(directory, state.Directory);

        var folder = fixture.Run("offline", "folder", "--parent", fixture.RootId.ToString(), "--name", "Cached folder");
        Ok(folder);
        var resumed = fixture.Run("offline", "open", "--cache", "Repo");
        Ok(resumed);
        Assert.Contains("Resumed offline cache 'Repo'", resumed.Error, StringComparison.Ordinal);
        Assert.Contains("1 pending change(s)", resumed.Error, StringComparison.Ordinal);

        // A refreshed cache starts no pending journal: opening it for editing promotes server-current to base.
        var refreshDir = fixture.CreateLazyCache(rootDirectory: Path.Combine(fixture.TempDirectory, "refresh-root"), anchorName: "RefreshRepo");
        fixture.RefreshLazyCache(refreshDir, "Refreshed document");
        var openedRefresh = fixture.Run("offline", "open", "--cache-dir", refreshDir);
        Ok(openedRefresh);
        using (var workspace = await fixture.OpenWorkspaceAsync())
        {
            var baseDocuments = Encoding.UTF8.GetString((await workspace.Store.Base.ReadAsync("tree/documents.jsonl"))!);
            Assert.Contains("Refreshed document", baseDocuments, StringComparison.Ordinal);
            Assert.Empty(await workspace.Store.ReadJournalAsync());
        }
    }

    [Fact]
    public async Task Opening_an_unknown_signing_key_or_an_exporter_copy_is_refused_by_name()
    {
        using var fixture = new CliOfflineFixture();
        var exporterPath = Path.Combine(fixture.TempDirectory, "exporter.alcifra");
        await fixture.WriteSealedArchive(exporterPath, fixture.Snapshot(), exporter: true);

        var exporter = fixture.Run("offline", "open", exporterPath);
        Assert.True(exporter.Exit == 4, exporter.Combined);
        Assert.Contains("source-exporter", exporter.Error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("read-only", exporter.Error, StringComparison.OrdinalIgnoreCase);

        var noKeys = fixture.Run("offline", "open", fixture.RoadArchivePath);
        Assert.Equal(4, noKeys.Exit);
        Assert.Contains("No archive signing keys are known", noKeys.Error, StringComparison.Ordinal);
        Assert.Contains("--signing-key", noKeys.Error, StringComparison.Ordinal);
    }

    private static byte[] MiniPdf()
    {
        using var document = new PdfDocument();
        var page = document.AddPage();
        page.Width = XUnit.FromPoint(595);
        page.Height = XUnit.FromPoint(842);
        using (var gfx = XGraphics.FromPdfPage(page))
        {
            gfx.DrawRectangle(XBrushes.LightGray, new XRect(40, 40, 515, 60));
        }

        using var stream = new MemoryStream();
        document.Save(stream, false);
        return stream.ToArray();
    }
}
