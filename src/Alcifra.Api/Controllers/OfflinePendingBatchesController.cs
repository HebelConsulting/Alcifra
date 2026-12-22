using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.OfflineSync;
using Alcifra.ApiClient.Offline;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Staged pending-sync batches (ADR 1230 slice 6): a user-scoped transport store for unresolved journal entries,
/// their dependency closure and opaque content blobs between the user's devices. The root advertises the collection
/// as <c>offlineSyncPendingBatches</c> (with the <c>offlinePendingBatches</c> alias); the batch resource advertises
/// its <c>self</c> and per-blob <c>confirm</c> links.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/offline-sync/pending-batches")]
[Authorize]
public class OfflinePendingBatchesController(OfflinePendingBatchService batches) : ControllerBase
{
    public class PendingEntryRequest
    {
        public JsonElement Entry { get; set; }

        public bool Unresolved { get; set; } = true;
    }

    public class PendingBlobDeclarationRequest
    {
        public string Sha256 { get; set; } = string.Empty;

        public long SizeBytes { get; set; }

        public string? ContentType { get; set; }

        public bool Sealed { get; set; }
    }

    public class CreatePendingBatchRequest
    {
        public Guid BatchId { get; set; }

        public Guid JournalId { get; set; }

        public Guid DeviceId { get; set; }

        public string? DeviceName { get; set; }

        public List<PendingEntryRequest>? Entries { get; set; }

        public List<PendingBlobDeclarationRequest>? Blobs { get; set; }
    }

    [HttpPost]
    public async Task<IActionResult> CreateOrResume(
        [FromBody] CreatePendingBatchRequest request, CancellationToken cancellationToken)
    {
        if (request.Entries is not { Count: > 0 } rawEntries)
        {
            throw new OfflinePendingBatchInvalidException("The request carries no journal entries.");
        }

        var entries = new List<OfflinePendingEntryInput>(rawEntries.Count);
        foreach (var raw in rawEntries)
        {
            SyncJournalEntry entry;
            try
            {
                entry = SyncJournal.ParseEntry(raw.Entry);
            }
            catch (SyncException exception)
            {
                throw new OfflinePendingBatchInvalidException(
                    $"The pending batch carries an invalid journal entry: {exception.Message}");
            }

            entries.Add(new OfflinePendingEntryInput(entry, raw.Unresolved));
        }

        var blobs = request.Blobs?
            .Select(b => new OfflinePendingBlobInput(b.Sha256, b.SizeBytes, b.ContentType, b.Sealed))
            .ToList();
        var (resource, created) = await batches.CreateOrResumeAsync(
            request.BatchId, request.JournalId, request.DeviceId, request.DeviceName,
            entries, blobs, cancellationToken);
        return created
            ? Created($"/api/offline-sync/pending-batches/{resource.BatchId}", resource)
            : Ok(resource);
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken) =>
        Ok(await batches.ListAsync(cancellationToken));

    [HttpHead]
    public IActionResult HeadList() => NoContent();

    [HttpGet("{batchId:guid}")]
    public async Task<IActionResult> Get(Guid batchId, CancellationToken cancellationToken) =>
        Ok(await batches.GetAsync(batchId, cancellationToken));

    [HttpHead("{batchId:guid}")]
    public async Task<IActionResult> Head(Guid batchId, CancellationToken cancellationToken)
    {
        await batches.HeadAsync(batchId, cancellationToken);
        return NoContent();
    }

    [HttpPut("{batchId:guid}/blobs/{sha256}")]
    public async Task<IActionResult> ConfirmBlob(Guid batchId, string sha256, CancellationToken cancellationToken) =>
        Ok(await batches.ConfirmBlobAsync(batchId, sha256, cancellationToken));

    [HttpDelete("{batchId:guid}")]
    public async Task<IActionResult> Discard(Guid batchId, CancellationToken cancellationToken)
    {
        await batches.DiscardAsync(batchId, cancellationToken);
        return NoContent();
    }
}
