using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;
using Alcifra.Cli.Commands;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;
using Microsoft.Extensions.Logging;

namespace Alcifra.UnitTests;

/// <summary>
/// The <c>alcifra offline</c> resolution, merge-tool, sync and signing paths (ADR 1230 slice 5, ADR 1246): journal
/// rewrites through the shared resolver, the external merge-tool contract, one signed batch per sync with one PIN
/// prompt, the enrolment guide when no signing key is available, and the per-device settings.
/// </summary>
[Collection("console")]
public sealed class CliOfflineResolveAndSyncTests
{
    private static void Ok(CliRun run) => Assert.True(run.Exit == 0, $"exit {run.Exit}\n{run.Combined}");

    private static async Task<string> OpenArchiveAsync(CliOfflineFixture fixture)
    {
        var open = fixture.Run("offline", "open", fixture.RoadArchivePath, "--signing-key", fixture.SigningKeyPemPath);
        Ok(open);
        return open.Error;
    }

    private static SyncJournalEntry Entry(IReadOnlyList<SyncJournalEntry> journal, SyncOperationKind operation, Guid? documentId = null) =>
        journal.Last(e => e.Operation == operation && (documentId is null || e.Target.DocumentId == documentId));

    [Fact]
    public async Task Resolve_keeps_local_edits_merged_index_field_and_both_sides_and_discards()
    {
        using var fixture = new CliOfflineFixture();
        await OpenArchiveAsync(fixture);

        Ok(fixture.Run("offline", "rename", fixture.DocId.ToString(), "--name", "Offline rename"));
        Ok(fixture.Run("offline", "field", "set", fixture.DocId.ToString(), "--field", "Case number", "--value", "local"));
        Ok(fixture.Run("offline", "annotation", "update", "--document", fixture.DocId.ToString(),
            "--version", fixture.VersionId.ToString(), "--annotation", fixture.AnnotationId.ToString(),
            "--page", "0", "--kind", "0", "--position-x", "0.1", "--position-y", "0.2", "--text", "Local note"));
        Ok(fixture.Run("offline", "tags", "set", fixture.DocId.ToString(), "--tag", "base-tag", "--tag", "server-conflict"));
        Ok(fixture.Run("offline", "chat", "add", "--document", fixture.DocId.ToString(), "--body", "Discard me"));

        var journal = await fixture.JournalAsync();
        var rename = Entry(journal, SyncOperationKind.Rename, fixture.DocId);
        var field = Entry(journal, SyncOperationKind.IndexFieldSet, fixture.DocId);
        var annotation = Entry(journal, SyncOperationKind.AnnotationUpdated, fixture.DocId);
        var tag = Entry(journal, SyncOperationKind.TagAdded, fixture.DocId);
        var chat = Entry(journal, SyncOperationKind.ChatMessageAdded, fixture.DocId);

        await fixture.SetConflictAsync(rename.IdempotencyKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "document",
            EntityId = fixture.DocId,
            Name = "Server name",
            DocumentEtag = "\"server-etag\"",
            Present = true,
        });
        await fixture.SetConflictAsync(field.IdempotencyKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "indexField",
            FieldDefinitionId = fixture.FieldId,
            Values = ["server"],
            Etag = "\"server-field\"",
        });
        await fixture.SetConflictAsync(annotation.IdempotencyKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "annotation",
            EntityId = fixture.AnnotationId,
            AnnotationId = fixture.AnnotationId,
            MarkupKind = 0,
            PageIndex = 0,
            PositionX = 0.1,
            PositionY = 0.2,
            Text = "Server note",
            Color = "#FFEB3B",
            Present = true,
        });
        await fixture.SetConflictAsync(tag.IdempotencyKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "tag",
            Tag = "server-conflict",
            Present = false,
        });
        await fixture.SetConflictAsync(chat.IdempotencyKey, "refused", null, "INSUFFICIENT_RIGHTS");

        var changes = fixture.Run("offline", "changes");
        Ok(changes);
        Assert.Contains(changes.OutLines, line => line.Contains("conflicted", StringComparison.Ordinal));
        Assert.Contains(changes.OutLines, line => line.Contains("refused", StringComparison.Ordinal));
        Assert.Contains(changes.OutLines, line => line.Contains("INSUFFICIENT_RIGHTS", StringComparison.Ordinal));

        Ok(fixture.Run("offline", "resolve", rename.IdempotencyKey.ToString(), "--action", "keep-local"));
        Ok(fixture.Run("offline", "resolve", field.IdempotencyKey.ToString(), "--action", "edit-field", "--value", "merged-a", "--value", "merged-b"));
        Ok(fixture.Run("offline", "resolve", annotation.IdempotencyKey.ToString(), "--action", "keep-both"));
        Ok(fixture.Run("offline", "resolve", tag.IdempotencyKey.ToString(), "--action", "keep-server"));
        Ok(fixture.Run("offline", "discard", chat.IdempotencyKey.ToString()));

        journal = await fixture.JournalAsync();
        Assert.Equal(3, journal.Count);
        var keptRename = Entry(journal, SyncOperationKind.Rename, fixture.DocId);
        Assert.NotEqual(rename.IdempotencyKey, keptRename.IdempotencyKey);
        Assert.Equal("\"server-etag\"", keptRename.Base!.DocumentEtag);
        Assert.Equal("Offline rename", SyncJournal.PayloadOf<RenamePayload>(keptRename).Name);

        var mergedField = Entry(journal, SyncOperationKind.IndexFieldSet, fixture.DocId);
        Assert.NotEqual(field.IdempotencyKey, mergedField.IdempotencyKey);
        Assert.Equal(["merged-a", "merged-b"], SyncJournal.PayloadOf<IndexFieldPayload>(mergedField).Values);
        Assert.Equal(OfflineSyncFingerprint.IndexField(["server"]), mergedField.Base!.ItemFingerprint);

        var keptAnnotation = Entry(journal, SyncOperationKind.AnnotationAdded, fixture.DocId);
        Assert.Equal("Local note", SyncJournal.PayloadOf<AnnotationPayload>(keptAnnotation).Text);

        await fixture.SetStateAsync(state =>
        {
            Assert.False(state.Entries.ContainsKey(rename.IdempotencyKey));
            Assert.False(state.Entries.ContainsKey(field.IdempotencyKey));
            Assert.False(state.Entries.ContainsKey(tag.IdempotencyKey));
            Assert.False(state.Entries.ContainsKey(chat.IdempotencyKey));
        });
    }

    [Fact]
    public async Task Resolve_files_duplicate_retargets_new_items_and_versions_and_converts_a_version_to_a_document()
    {
        using var fixture = new CliOfflineFixture();
        await OpenArchiveAsync(fixture);
        var content = fixture.ContentFile("dup.txt", "duplicate content");

        var duplicate = fixture.Run("offline", "document", "--parent", fixture.FolderId.ToString(), "--name", "Duplicate.txt",
            "--file", content, "--mask-version", fixture.MaskVersionId.ToString());
        Ok(duplicate);
        var duplicateId = Guid.Parse(Assert.Single(duplicate.OutLines));
        var duplicateKey = Entry(await fixture.JournalAsync(), SyncOperationKind.NewDocument, duplicateId).IdempotencyKey;
        await fixture.SetConflictAsync(duplicateKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "content",
            Duplicates = [new OfflineSyncDuplicateCandidate { Id = Guid.NewGuid(), Name = "Existing document", Href = "/api/documents/x" }],
        });
        Ok(fixture.Run("offline", "resolve", duplicateKey.ToString(), "--action", "file-duplicate"));
        var allowed = Entry(await fixture.JournalAsync(), SyncOperationKind.NewDocument, duplicateId);
        Assert.True(SyncJournal.PayloadOf<NewDocumentPayload>(allowed).AllowDuplicate);

        Ok(fixture.Run("offline", "folder", "--parent", fixture.FolderId.ToString(), "--name", "Retarget me"));
        var folder = Entry(await fixture.JournalAsync(), SyncOperationKind.NewFolder);
        await fixture.SetConflictAsync(folder.IdempotencyKey, "refused", null, "PARENT_GONE");
        Ok(fixture.Run("offline", "resolve", folder.IdempotencyKey.ToString(), "--action", "retarget", "--parent", fixture.RootId.ToString()));
        var retargeted = Entry(await fixture.JournalAsync(), SyncOperationKind.NewFolder);
        Assert.Equal(fixture.RootId, retargeted.Target.ParentId);

        Ok(fixture.Run("offline", "version", "--document", fixture.DocId.ToString(), "--file", content));
        var firstVersion = Entry(await fixture.JournalAsync(), SyncOperationKind.NewVersion, fixture.DocId);
        Ok(fixture.Run("offline", "resolve", firstVersion.IdempotencyKey.ToString(), "--action", "retarget-new",
            "--parent", fixture.FolderId.ToString(), "--name", "Filed elsewhere"));
        var asNewDocument = (await fixture.JournalAsync()).Single(e =>
            e.Operation == SyncOperationKind.NewDocument && SyncJournal.PayloadOf<NewDocumentPayload>(e).Name == "Filed elsewhere");
        Assert.Equal(fixture.FolderId, asNewDocument.Target.ParentId);

        Ok(fixture.Run("offline", "version", "--document", fixture.DocId.ToString(), "--file", content));
        var secondVersion = (await fixture.JournalAsync()).Last(e => e.Operation == SyncOperationKind.NewVersion && e.Target.DocumentId == fixture.DocId);
        Ok(fixture.Run("offline", "resolve", secondVersion.IdempotencyKey.ToString(), "--action", "retarget-version",
            "--document", fixture.TargetDocId.ToString()));
        var retargetedVersion = (await fixture.JournalAsync()).Single(e => e.Operation == SyncOperationKind.NewVersion);
        Assert.Equal(fixture.TargetDocId, retargetedVersion.Target.DocumentId);
        Assert.Equal(fixture.TargetVersionId, retargetedVersion.Base!.VersionId);
        Assert.Equal(fixture.TargetSha, retargetedVersion.Base.Sha256);

        Ok(fixture.Run("offline", "chat", "add", "--document", fixture.DocId.ToString(), "--body", "Discard via resolve"));
        var chat = Entry(await fixture.JournalAsync(), SyncOperationKind.ChatMessageAdded, fixture.DocId);
        Ok(fixture.Run("offline", "resolve", chat.IdempotencyKey.ToString(), "--action", "discard"));
        Assert.DoesNotContain(await fixture.JournalAsync(), e => e.IdempotencyKey == chat.IdempotencyKey);
    }

    [Fact]
    public async Task Merge_tool_resolves_a_version_conflict_through_the_configured_command_and_refuses_a_failed_tool()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var fixture = new CliOfflineFixture();
        await OpenArchiveAsync(fixture);
        var tool = fixture.ContentFile("merge-tool.txt", "LOCAL");
        var mergeCommand = "/bin/sh -c 'cat \"$1\" \"$2\" \"$3\" > \"$4\"' merge {base} {local} {server} {result}";
        Ok(fixture.Run("offline", "settings", "set", "--merge-tool", mergeCommand));

        Ok(fixture.Run("offline", "version", "--document", fixture.DocId.ToString(), "--file", tool));
        var version = Entry(await fixture.JournalAsync(), SyncOperationKind.NewVersion, fixture.DocId);
        var serverContent = Encoding.UTF8.GetBytes("SERVER");
        var serverVersionId = Guid.NewGuid();
        await fixture.SetConflictAsync(version.IdempotencyKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "version",
            EntityId = fixture.DocId,
            VersionId = serverVersionId,
            Sha256 = CliOfflineFixture.Sha(serverContent),
            VersionNumber = 2,
            Present = true,
        });

        var requests = new List<string>();
        var core = fixture.Core(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            requests.Add($"{request.Method} {path}");
            if (path == "/api")
            {
                return Task.FromResult(CliOfflineFixture.Json("""{"links":[{"rel":"document","href":"/api/documents/{id}","method":"GET"}]}"""));
            }

            if (path == $"/api/documents/{fixture.DocId}")
            {
                return Task.FromResult(CliOfflineFixture.Json($$"""{"id":"{{fixture.DocId}}","links":[{"rel":"versions","href":"/api/documents/{{fixture.DocId}}/versions","method":"GET"}]}"""));
            }

            if (path == $"/api/documents/{fixture.DocId}/versions")
            {
                return Task.FromResult(CliOfflineFixture.Json($$"""{"currentVersionId":"{{serverVersionId}}","versions":[{"id":"{{serverVersionId}}","versionNumber":2,"status":"Confirmed","fileExtension":".txt","links":[{"rel":"download","href":"/api/download/server","method":"GET"}]}]}"""));
            }

            if (path == "/api/download/server")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(serverContent) });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        OfflineCliHost.CoreFactory = (_, _) => core;

        var run = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "resolve", version.IdempotencyKey.ToString(), "--action", "merge-tool");
        Ok(run);
        Assert.Contains("GET /api/download/server", requests);

        var journal = await fixture.JournalAsync();
        var merged = Assert.Single(journal);
        var payload = SyncJournal.PayloadOf<NewVersionPayload>(merged);
        var expected = Encoding.UTF8.GetBytes("base contentLOCALSERVER");
        Assert.Equal(CliOfflineFixture.Sha(expected), payload.Sha256);
        Assert.Equal(serverVersionId, merged.Base!.VersionId);
        Assert.Equal(CliOfflineFixture.Sha(serverContent), merged.Base.Sha256);
        using (var workspace = await fixture.OpenWorkspaceAsync())
        {
            Assert.Equal(expected, await workspace.Store.ReadLocalBlobAsync(payload.Sha256));
        }

        // A failing merge tool leaves the conflict untouched and fails with the tool's reason (exit 4).
        Ok(fixture.Run("offline", "discard", merged.IdempotencyKey.ToString()));
        Ok(fixture.Run("offline", "version", "--document", fixture.DocId.ToString(), "--file", tool));
        var failingVersion = (await fixture.JournalAsync()).Last(e => e.Operation == SyncOperationKind.NewVersion);
        await fixture.SetConflictAsync(failingVersion.IdempotencyKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "version",
            EntityId = fixture.DocId,
            VersionId = serverVersionId,
            Sha256 = CliOfflineFixture.Sha(serverContent),
            VersionNumber = 2,
            Present = true,
        });
        Ok(fixture.Run("offline", "settings", "set", "--merge-tool", "/bin/sh -c 'exit 3'"));
        var failed = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "resolve", failingVersion.IdempotencyKey.ToString(), "--action", "merge-tool");
        Assert.True(failed.Exit == 4, failed.Combined);
        Assert.Contains("exited with code 3", failed.Error, StringComparison.Ordinal);
        Assert.Contains(await fixture.JournalAsync(), e => e.IdempotencyKey == failingVersion.IdempotencyKey);
    }

    [Fact]
    public async Task Merge_duplicate_resolves_the_candidate_state_and_translates_selected_items()
    {
        using var fixture = new CliOfflineFixture();
        await OpenArchiveAsync(fixture);
        var content = fixture.ContentFile("dup.txt", "duplicate content");
        Ok(fixture.Run("offline", "document", "--parent", fixture.FolderId.ToString(), "--name", "Duplicate.txt",
            "--file", content, "--mask-version", fixture.MaskVersionId.ToString()));
        var duplicateId = Entry(await fixture.JournalAsync(), SyncOperationKind.NewDocument).Target.DocumentId!.Value;
        Ok(fixture.Run("offline", "tags", "set", duplicateId.ToString(), "--tag", "urgent"));

        var candidateId = Guid.NewGuid();
        var candidateVersionId = Guid.NewGuid();
        var candidateSha = new string('e', 64);
        var sourceKey = Entry(await fixture.JournalAsync(), SyncOperationKind.NewDocument, duplicateId).IdempotencyKey;
        await fixture.SetConflictAsync(sourceKey, "conflicted", new OfflineSyncConflict
        {
            Kind = "content",
            Duplicates = [new OfflineSyncDuplicateCandidate { Id = candidateId, Name = "Existing document", Href = $"/api/documents/{candidateId}" }],
        });

        var core = fixture.Core(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == $"/api/documents/{candidateId}")
            {
                return Task.FromResult(CliOfflineFixture.Json($$"""
                    {"id":"{{candidateId}}","name":"Existing document","links":[
                      {"rel":"mask","href":"/api/masks/{{fixture.MaskId}}","method":"GET"},
                      {"rel":"index-data","href":"/api/documents/{{candidateId}}/index-data","method":"GET"},
                      {"rel":"versions","href":"/api/documents/{{candidateId}}/versions","method":"GET"},
                      {"rel":"tags","href":"/api/documents/{{candidateId}}/tags","method":"GET"}]}
                    """));
            }

            if (path == $"/api/masks/{fixture.MaskId}")
            {
                return Task.FromResult(CliOfflineFixture.Json($$"""{"maskId":"{{fixture.MaskId}}","maskVersionId":"{{fixture.MaskVersionId}}","links":[]}"""));
            }

            if (path == $"/api/documents/{candidateId}/index-data")
            {
                return Task.FromResult(CliOfflineFixture.Json($$"""
                    {"fields":[{"fieldDefinitionId":"{{fixture.FieldId}}","fieldName":"Case number","values":["existing"]}]}
                    """));
            }

            if (path == $"/api/documents/{candidateId}/versions")
            {
                return Task.FromResult(CliOfflineFixture.Json($$"""
                    {"currentVersionId":"{{candidateVersionId}}","versions":[{"id":"{{candidateVersionId}}","versionNumber":1,"status":"Confirmed","sha256Hash":"{{candidateSha}}"}]}
                    """));
            }

            if (path == $"/api/documents/{candidateId}/tags")
            {
                return Task.FromResult(CliOfflineFixture.Json("""{"tags":[]}"""));
            }

            throw new InvalidOperationException($"Unexpected request {request.RequestUri}");
        });
        OfflineCliHost.CoreFactory = (_, _) => core;

        var run = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "resolve", sourceKey.ToString(),
            "--action", "merge-duplicate", "--duplicate", candidateId.ToString());
        Ok(run);

        var journal = await fixture.JournalAsync();
        Assert.DoesNotContain(journal, e => e.Operation == SyncOperationKind.NewDocument && e.Target.DocumentId == duplicateId);
        var mergedTag = Assert.Single(journal, e => e.Operation == SyncOperationKind.TagAdded && e.Target.DocumentId == candidateId);
        Assert.Equal("urgent", SyncJournal.PayloadOf<TagPayload>(mergedTag).Tag);
        Assert.Equal(OfflineSyncFingerprint.Tag(false, "urgent"), mergedTag.Base!.ItemFingerprint);
        SyncJournal.Validate(journal);
    }

    [Fact]
    public async Task Sync_signs_one_batch_once_advances_base_and_reports_a_conflict()
    {
        using var fixture = new CliOfflineFixture();
        await OpenArchiveAsync(fixture);
        Ok(fixture.Run("offline", "rename", fixture.DocId.ToString(), "--name", "Road renamed"));
        Ok(fixture.Run("offline", "chat", "add", "--document", fixture.DocId.ToString(), "--body", "Hello road"));

        var server = new FakeSyncServer();
        var core = fixture.Core(server.Handle);
        OfflineCliHost.CoreFactory = (_, _) => core;
        var key = new TestOfflineSigningKey(fixture.OfflineSigner, Guid.NewGuid());
        OfflineCliHost.SigningKeyResolver = (_, _, _) => Task.FromResult<IOfflineSigningKey>(key);

        var run = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "sync");
        Ok(run);
        Assert.Equal(1, key.SignCalls);   // two changes, one signed batch, one presence prompt
        Assert.Contains("2 applied", run.Error, StringComparison.Ordinal);
        Assert.Empty(await fixture.JournalAsync());
        using (var workspace = await fixture.OpenWorkspaceAsync())
        {
            var baseDocuments = Encoding.UTF8.GetString((await workspace.Store.Base.ReadAsync("tree/documents.jsonl"))!);
            Assert.Contains("Road renamed", baseDocuments, StringComparison.Ordinal);
        }

        // Selected sync applies only the named change; a conflicted response exits 1 and stays pending.
        Ok(fixture.Run("offline", "tags", "set", fixture.DocId.ToString(), "--tag", "base-tag", "--tag", "road-tag"));
        Ok(fixture.Run("offline", "rename", fixture.DocId.ToString(), "--name", "Second rename"));
        var journal = await fixture.JournalAsync();
        var tagEntry = Entry(journal, SyncOperationKind.TagAdded, fixture.DocId);
        var conflictingKey = Entry(journal, SyncOperationKind.Rename, fixture.DocId).IdempotencyKey;
        server.ConflictKeys.Add(conflictingKey);
        var secondKey = new TestOfflineSigningKey(fixture.OfflineSigner, Guid.NewGuid());
        OfflineCliHost.SigningKeyResolver = (_, _, _) => Task.FromResult<IOfflineSigningKey>(secondKey);

        var partial = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "sync");
        Assert.True(partial.Exit == 1, $"expected partial failure, got {partial.Exit}\n{partial.Combined}");
        Assert.Contains("1 applied", partial.Error, StringComparison.Ordinal);
        Assert.Contains("1 conflicted", partial.Error, StringComparison.Ordinal);
        Assert.Equal(1, secondKey.SignCalls);
        journal = await fixture.JournalAsync();
        Assert.Equal(conflictingKey, Assert.Single(journal).IdempotencyKey);
        var changes = fixture.Run("offline", "changes");
        Ok(changes);
        var rows = changes.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).ToList();
        Assert.Contains(rows, cells => cells[2] == "conflicted" && cells[0] == conflictingKey.ToString("D"));
        _ = tagEntry;
    }

    [Fact]
    public async Task Signing_prompts_once_per_batch_never_logs_the_pin_and_refuses_with_an_enrolment_guide()
    {
        using var fixture = new CliOfflineFixture();
        await OpenArchiveAsync(fixture);
        Ok(fixture.Run("offline", "chat", "add", "--document", fixture.DocId.ToString(), "--body", "Sign me"));
        var server = new FakeSyncServer();
        var core = fixture.Core(server.Handle);
        OfflineCliHost.CoreFactory = (_, _) => core;
        var promptKey = new TestOfflineSigningKey(fixture.OfflineSigner, Guid.NewGuid()) { UseCardPrompt = true };
        OfflineCliHost.SigningKeyResolver = (_, _, _) => Task.FromResult<IOfflineSigningKey>(promptKey);
        const string knownPin = "482913";
        OfflineCliHost.PinReader = (prompt, logger) =>
        {
            logger.LogInformation("{Prompt}", prompt);
            return knownPin;
        };

        var run = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "sync");
        Ok(run);
        Assert.Equal(1, promptKey.SignCalls);
        Assert.Equal(new[] { (string?)knownPin }, promptKey.PromptAnswers);
        Assert.Contains("PIN for Test token", run.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(knownPin, run.Out, StringComparison.Ordinal);
        Assert.DoesNotContain(knownPin, run.Error, StringComparison.Ordinal);

        // The prompt itself writes the question and never the answer.
        var promptLogger = new TestLogger();
        OfflineCliHost.PinReader = (prompt, logger) =>
        {
            logger.LogInformation("{Prompt}", prompt);
            return knownPin;
        };
        var answer = await OfflineSigning.PromptFor(promptLogger)(new CardBeingUnlocked("Test token", "0001", "Digital Signature"));
        Assert.Equal(knownPin, answer);
        Assert.Contains(promptLogger.Lines, line => line.Contains("PIN for Test token", StringComparison.Ordinal));
        Assert.DoesNotContain(promptLogger.Lines, line => line.Contains(knownPin, StringComparison.Ordinal));

        // No enrolled offline-signing certificate: fail non-zero with the exact enrolment command.
        var refusalCore = fixture.Core(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api" => CliOfflineFixture.Json("""{"links":[{"rel":"certificates","href":"/api/certificates","method":"GET"}]}"""),
            "/api/certificates" => CliOfflineFixture.Json("[]"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));
        OfflineCliHost.CoreFactory = (_, _) => refusalCore;
        OfflineCliHost.SigningKeyResolver = OfflineSigning.ResolveAsync;
        CardCertificates.Reader = _ => [];
        Ok(fixture.Run("offline", "chat", "add", "--document", fixture.DocId.ToString(), "--body", "Refuse me"));
        var refused = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "sync");
        Assert.True(refused.Exit == 4, refused.Combined);
        Assert.Contains("No offline-signing certificate is enrolled", refused.Error, StringComparison.Ordinal);
        Assert.Contains("alcifra certificate enrol", refused.Error, StringComparison.Ordinal);
        Assert.Contains("--purpose offline-signing", refused.Error, StringComparison.Ordinal);
        Assert.Contains("--device-id", refused.Error, StringComparison.Ordinal);

        // An enrolled certificate that is not on a card this computer can read is named by its label and thumbprint.
        var certificateThumbprint = OfflineSigning.ThumbprintOf(fixture.OfflineSigner);
        var deviceId = Guid.NewGuid();
        var enrolledCore = fixture.Core(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api" => CliOfflineFixture.Json("""{"links":[{"rel":"certificates","href":"/api/certificates","method":"GET"}]}"""),
            "/api/certificates" => CliOfflineFixture.Json($$"""
                [{"label":"Signing key","serial":"01","notAfter":"2027-12-22T00:00:00Z","usable":true,"attestation":"attested",
                  "thumbprint":"{{certificateThumbprint}}","purpose":"offlineSigning","deviceId":"{{deviceId}}","deviceName":"Laptop"}]
                """),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        }));
        OfflineCliHost.CoreFactory = (_, _) => enrolledCore;
        var notPresent = fixture.RunWith(fixture.ApiRoot, "test-token", "offline", "sync");
        Assert.True(notPresent.Exit == 4, notPresent.Combined);
        Assert.Contains("not on a card this computer can read", notPresent.Error, StringComparison.Ordinal);
        Assert.Contains("Signing key", notPresent.Error, StringComparison.Ordinal);

        // A card holding the enrolled certificate resolves to a CardOfflineSigningKey bound to the device.
        CardCertificates.Reader = _ => [new CardCertificates.Found("Token", "0001", "Digital Signature", fixture.OfflineSigner)];
        var resolved = await OfflineSigning.ResolveAsync(enrolledCore, new TestLogger(), CancellationToken.None);
        var cardKey = Assert.IsType<CardOfflineSigningKey>(resolved);
        Assert.Equal(deviceId, cardKey.DeviceId);
        Assert.Equal(certificateThumbprint, OfflineSigning.ThumbprintOf(cardKey.Certificate));
    }

    [Fact]
    public void Settings_show_and_set_round_trip_and_keep_unnamed_values()
    {
        using var fixture = new CliOfflineFixture();
        var command = "merge {base} {local} {server} {result}";
        Ok(fixture.Run("offline", "settings", "set", "--auto-sync", "false", "--merge-tool", command));
        var saved = OfflineSyncDeviceSettingsFile.Load();
        Assert.False(saved.AutoSyncEnabled);
        Assert.Equal(command, saved.MergeToolCommand);

        Ok(fixture.Run("offline", "settings", "set", "--auto-sync", "true"));
        saved = OfflineSyncDeviceSettingsFile.Load();
        Assert.True(saved.AutoSyncEnabled);
        Assert.Equal(command, saved.MergeToolCommand);

        var show = fixture.Run("offline", "settings", "show");
        Ok(show);
        Assert.Contains("Auto-sync: on", show.Error, StringComparison.Ordinal);
        Assert.Contains($"Merge tool: {command}", show.Error, StringComparison.Ordinal);

        Ok(fixture.Run("offline", "settings", "set", "--merge-tool", "none"));
        var cleared = fixture.Run("offline", "settings", "show");
        Ok(cleared);
        Assert.Contains("Merge tool: (none)", cleared.Error, StringComparison.Ordinal);
        Assert.True(OfflineSyncDeviceSettingsFile.Load().AutoSyncEnabled);

        var usage = fixture.Run("offline", "settings", "set");
        Assert.Equal(2, usage.Exit);
    }

    private sealed class FakeSyncServer
    {
        public HashSet<Guid> ConflictKeys { get; } = [];

        public async Task<HttpResponseMessage> Handle(HttpRequestMessage request)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/api")
            {
                return CliOfflineFixture.Json("""{"links":[{"rel":"offlineSyncBatches","href":"/api/offline-sync-batches","method":"POST"}]}""");
            }

            if (request.Method == HttpMethod.Post && path == "/api/offline-sync-batches")
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                var entries = body.RootElement.GetProperty("entries").EnumerateArray()
                    .Select(ReadEntry)
                    .ToList();
                _current = entries;
                var batchId = Guid.NewGuid();
                var first = entries.Min(e => e.Sequence);
                var last = entries.Max(e => e.Sequence);
                return CliOfflineFixture.Json($$"""
                    {"batchId":"{{batchId}}","journalId":"{{Guid.NewGuid()}}","deviceId":"{{Guid.NewGuid()}}","deviceName":"device",
                     "certificateThumbprint":"","status":"active","firstSequence":{{first}},"lastSequence":{{last}},
                     "entryCount":{{entries.Count}},"entriesHash":"","createdAt":"2026-12-22T00:00:00Z",
                     "updatedAt":"2026-12-22T00:00:00Z","expiresAt":"2027-01-22T00:00:00Z","appliedCount":0,
                     "conflictedCount":0,"refusedCount":0,"waitingCount":0,"pendingCount":{{entries.Count}},"blobs":[],
                     "entries":[{{string.Join(",", entries.Select(e => EntryJson(e, "pending")))}}],
                     "links":[{"rel":"self","href":"/api/offline-sync-batches/{{batchId}}","method":"GET"},
                              {"rel":"apply","href":"/api/offline-sync-batches/{{batchId}}/apply","method":"POST"}]}
                    """, HttpStatusCode.Created);
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/apply", StringComparison.Ordinal))
            {
                var entries = _current;
                var applied = entries.Where(e => !ConflictKeys.Contains(e.KeyId)).ToList();
                var conflicted = entries.Where(e => ConflictKeys.Contains(e.KeyId)).ToList();
                var all = entries.Select(e => EntryJson(e, ConflictKeys.Contains(e.KeyId) ? "conflicted" : "applied")).ToList();
                var batchId = Guid.NewGuid();
                return CliOfflineFixture.Json($$"""
                    {"batchId":"{{batchId}}","journalId":"{{Guid.NewGuid()}}","deviceId":"{{Guid.NewGuid()}}","deviceName":"device",
                     "certificateThumbprint":"","status":"completed","firstSequence":{{entries.Min(e => e.Sequence)}},
                     "lastSequence":{{entries.Max(e => e.Sequence)}},"entryCount":{{entries.Count}},"entriesHash":"",
                     "createdAt":"2026-12-22T00:00:00Z","updatedAt":"2026-12-22T00:00:00Z","expiresAt":"2027-01-22T00:00:00Z",
                     "completedAt":"2026-12-22T00:00:00Z","appliedCount":{{applied.Count}},"conflictedCount":{{conflicted.Count}},
                     "refusedCount":0,"waitingCount":0,"pendingCount":0,"blobs":[],
                     "entries":[{{string.Join(",", all)}}],
                     "links":[{"rel":"self","href":"/api/offline-sync-batches/{{batchId}}","method":"GET"}]}
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private List<PostedEntry> _current = [];

        private static PostedEntry ReadEntry(JsonElement entry) => new(
            entry.GetProperty("idempotencyKey").GetGuid(),
            entry.GetProperty("sequence").GetInt64(),
            entry.TryGetProperty("target", out var target) && target.TryGetProperty("documentId", out var documentId) && documentId.ValueKind == JsonValueKind.String
                ? documentId.GetGuid()
                : Guid.Empty);

        private static string EntryJson(PostedEntry entry, string status) => status switch
        {
            "applied" => $$"""{"sequence":{{entry.Sequence}},"idempotencyKey":"{{entry.KeyId}}","operation":0,"status":"applied","documentId":"{{entry.DocumentId}}","etag":"\"applied-etag\"","appliedAt":"2026-12-22T00:00:00Z"}""",
            "conflicted" => $$"""{"sequence":{{entry.Sequence}},"idempotencyKey":"{{entry.KeyId}}","operation":0,"status":"conflicted","documentId":"{{entry.DocumentId}}","errorCode":"OFFLINE_SYNC_CONFLICT","conflict":{"kind":"document","present":true,"documentEtag":"\"server\"","name":"Server name"} }""",
            _ => $$"""{"sequence":{{entry.Sequence}},"idempotencyKey":"{{entry.KeyId}}","operation":0,"status":"{{status}}","documentId":"{{entry.DocumentId}}"}""",
        };

        private sealed record PostedEntry(Guid KeyId, long Sequence, Guid DocumentId);
    }
}
