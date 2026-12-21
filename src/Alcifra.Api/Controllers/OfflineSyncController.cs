using System.Text.Json;
using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Errors.Exceptions.OfflineSync;
using Alcifra.Api.Hypermedia;
using Alcifra.Api.OfflineSync;
using Alcifra.ApiClient.Offline;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Offline write-back verification (ADR 1230, slice 2): verifies one signed batch — its header signature against the
/// caller's unrevoked OfflineSigning certificate, its selected journal entries and their hashes, its device and the
/// tenant's attestation/policy rules — and returns the verified claims without applying anything. Slice 3's signed
/// batch endpoint reuses the same verifier and adds the changes themselves.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/offline-sync")]
[Authorize]
public class OfflineSyncController(OfflineSigningVerifier verifier, OfflineSealAudienceService sealAudience) : ControllerBase
{
    public class VerifyRequest
    {
        public OfflineSyncBatchHeader? Header { get; set; }

        public OfflineSignatureAlgorithm? Algorithm { get; set; }

        /// <summary>Base64 of the raw signature over <see cref="OfflineSyncBatchHeader.CanonicalBytes"/>.</summary>
        public string? Signature { get; set; }

        /// <summary>The selected entries as the journal records them; each entry's own hash and the header's set hash are checked.</summary>
        public List<JsonElement>? Entries { get; set; }
    }

    public class VerifiedResource : HypermediaResource
    {
        public Guid BatchId { get; set; }
        public Guid JournalId { get; set; }
        public Guid DeviceId { get; set; }
        public string DeviceName { get; set; } = string.Empty;
        public string CertificateThumbprint { get; set; } = string.Empty;
        public long FirstSequence { get; set; }
        public long LastSequence { get; set; }
        public int EntryCount { get; set; }
        public string EntriesHash { get; set; } = string.Empty;
        public string Attestation { get; set; } = string.Empty;
    }

    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] VerifyRequest request, CancellationToken cancellationToken)
    {
        if (request.Header is null || request.Algorithm is not { } algorithm)
        {
            throw new OfflineSigningBatchException("The request carries no header or signature algorithm.");
        }

        var rawEntries = request.Entries;
        if (rawEntries is not { Count: > 0 })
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

        var batch = new OfflineSignedBatch
        {
            Header = request.Header,
            Algorithm = algorithm,
            Signature = request.Signature ?? string.Empty,
            Entries = entries,
        };
        var verified = await verifier.VerifyAsync(batch, cancellationToken);
        var resource = new VerifiedResource
        {
            BatchId = verified.BatchId,
            JournalId = verified.JournalId,
            DeviceId = verified.DeviceId,
            DeviceName = verified.DeviceName,
            CertificateThumbprint = verified.CertificateThumbprint,
            FirstSequence = verified.FirstSequence,
            LastSequence = verified.LastSequence,
            EntryCount = verified.EntryCount,
            EntriesHash = verified.EntriesHash,
            Attestation = verified.Attestation,
            Links = [new Link("self", "/api/offline-sync/verify", "POST")],
        };
        return Ok(resource);
    }

    [HttpGet("seal-audience")]
    public async Task<IActionResult> SealAudience(
        [FromQuery] Guid? documentId, [FromQuery] Guid? parentId, [FromQuery] Guid? maskId, CancellationToken cancellationToken) =>
        Ok(await sealAudience.GetAsync(documentId, parentId, maskId, cancellationToken));

    [HttpHead("seal-audience")]
    public async Task<IActionResult> HeadSealAudience(
        [FromQuery] Guid? documentId, [FromQuery] Guid? parentId, [FromQuery] Guid? maskId, CancellationToken cancellationToken)
    {
        _ = await sealAudience.GetAsync(documentId, parentId, maskId, cancellationToken);
        return NoContent();
    }
}
