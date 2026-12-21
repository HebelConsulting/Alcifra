using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.OfflineSync;
using Alcifra.ApiClient.Offline;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Offline write-back batches (ADR 1230 slice 3): create or resume one immutable signed batch, confirm staged blobs,
/// apply entries item-wise and read the current state. The root advertises the collection as
/// <c>offlineSyncBatches</c>; the batch resource advertises its own <c>self</c>, <c>apply</c> and per-blob
/// <c>confirm</c> links.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/offline-sync/batches")]
[Authorize]
public class OfflineSyncBatchesController(OfflineSyncBatchService batches) : ControllerBase
{
    public class CreateBatchRequest
    {
        public OfflineSyncBatchHeader? Header { get; set; }

        public OfflineSignatureAlgorithm? Algorithm { get; set; }

        public string? Signature { get; set; }

        public List<JsonElement>? Entries { get; set; }

        public List<BlobDeclarationRequest>? Blobs { get; set; }
    }

    public class BlobDeclarationRequest
    {
        public string Sha256 { get; set; } = string.Empty;

        public long SizeBytes { get; set; }

        public string? ContentType { get; set; }
    }

    [HttpPost]
    public async Task<IActionResult> CreateOrResume([FromBody] CreateBatchRequest request, CancellationToken cancellationToken)
    {
        if (request.Header is not { } header || request.Algorithm is not { } algorithm)
        {
            throw new OfflineSigningBatchException("The request carries no header or signature algorithm.");
        }

        if (request.Entries is not { Count: > 0 } rawEntries)
        {
            throw new OfflineSigningBatchException("The request carries no journal entries.");
        }

        IReadOnlyList<SyncJournalEntry> entries;
        try
        {
            entries = [.. rawEntries.Select(SyncJournal.ParseEntry)];
        }
        catch (SyncException exception)
        {
            throw new OfflineSigningBatchException($"The batch carries an invalid journal entry: {exception.Message}");
        }

        var signed = new OfflineSignedBatch
        {
            Header = header,
            Algorithm = algorithm,
            Signature = request.Signature ?? string.Empty,
            Entries = entries,
        };
        var blobs = request.Blobs?.Select(b => new OfflineSyncBlobDeclaration(b.Sha256, b.SizeBytes, b.ContentType)).ToList();
        var (resource, created) = await batches.CreateOrResumeAsync(signed, blobs, cancellationToken);
        return created
            ? Created($"/api/offline-sync/batches/{resource.BatchId}", resource)
            : Ok(resource);
    }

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

    [HttpPost("{batchId:guid}/apply")]
    public async Task<IActionResult> Apply(Guid batchId, CancellationToken cancellationToken) =>
        Ok(await batches.ApplyAsync(batchId, cancellationToken));
}
