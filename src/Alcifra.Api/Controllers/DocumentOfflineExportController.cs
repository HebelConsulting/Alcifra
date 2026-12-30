using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.Documents;
using Alcifra.Application.Abstractions;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The offline export (ADR 0927; #1759): what the caller may read of a document or folder, as an archive in the export
/// format (ADR 0347), for the phone's offline copy, which merges it in. One producer of the format: the regular
/// exporter, given the caller as its audience.
/// </summary>
/// <remarks>
/// <para>
/// <b>No <c>CanExport</c>:</b> the gate is the tenant's offline policy (ADR 0923), and the archive holds only what
/// the caller could read online anyway: documents they may see, content they may read, the current version as they
/// may read it, the visible folder chain above the anchor, no permissions.
/// </para>
/// <para>
/// <b>On a tenant that refuses plaintext doors</b> the export runs only where the Encryption Module allows it, with
/// content as envelopes to the caller's certificates and index data, chat and annotations ALWAYS sealed on this
/// posture (ADR 0928, #2785, ADR 1211); a tenant whose doors do not refuse plaintext may still have the module ask
/// for the sealed part. <b>Every export is recorded</b> in the audit trail (owner decision
/// 2026-10-14): data leaving onto a device is worth a line.
/// </para>
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/documents/{documentId:guid}")]
[Authorize]
public class DocumentOfflineExportController(
    AlcifraDbContext dbContext,
    DocumentAccessService access,
    RepositoryExporter exporter,
    StrictEnvelopeDelivery strictEnvelopes,
    ICurrentUserAccessor currentUser,
    ICurrentTenantAccessor currentTenant,
    IAuditRecorder audit,
    Infrastructure.Modules.ModuleOfflineExportPolicy modulePolicy,
    Infrastructure.Encryption.SmimeMessageEnveloper enveloper,
    Audience.ContentAudience contentAudience,
    Alcifra.Api.OfflineArchives.SealedArchiveExporter sealedExporter) : ControllerBase
{
    /// <summary>
    /// The SEALED offline archive (ADR 0961, owner decision 2026-12-03): the same subtree the plain export carries,
    /// in the signed <c>.alcifra</c> container — one key envelope sealed to the caller and the tenant's recovery
    /// certificate, every payload file sealed as it arrives. The desktop's offline mode opens it; signing keys are
    /// published beside it (<c>archiveSigningKeys</c>) so a client verifies the cover without the server.
    /// </summary>
    /// <param name="member">Members to seal to besides the caller, by e-mail (repeated query keys): the sealed-archive
    /// design's own vocabulary (ADR 0961 — exporter, chosen members, external recipients, recovery), reaching the command
    /// and client that offer it. Each must be a member of THIS tenant and hold a certificate, refused by name otherwise.</param>
    /// <param name="anchor">Further roots saved into the SAME archive (#2633): repositories and/or folders, one file,
    /// one seal. Each is gated exactly like the primary anchor, and one unreadable root refuses the whole archive.</param>
    /// <param name="filter">The shared document-filter GRAMMAR (#2633): refines which documents inside the chosen
    /// subtrees travel — folders always do. Parsed by the one shared parser; an invalid filter is refused by name.</param>
    [HttpGet("offline-archive")]
    public async Task<IActionResult> OfflineArchive(Guid documentId, [FromQuery(Name = "member")] string[]? member,
        [FromQuery(Name = "anchor")] Guid[]? anchor, [FromQuery(Name = "filter")] string? filter, CancellationToken cancellationToken)
    {
        if (await PreparedRequestAsync(documentId, member, anchor, filter, cancellationToken) is not { } prepared)
        {
            return NotFound();
        }

        Response.ContentType = "application/octet-stream";
        Response.Headers.ContentDisposition = $"attachment; filename=\"offline-{documentId:N}.alcifra\"";
        // The exporter writes through a zip stream synchronously where it copies payload parts; allowed here as for
        // the plain export's streamed body.
        if (HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>() is { } bodyControl)
        {
            bodyControl.AllowSynchronousIO = true;
        }

        await sealedExporter.ExportAsync(prepared.Request, Response.Body, cancellationToken);
        var roots = prepared.Request.RootIds.Count;
        await audit.RecordAsync(AuditActions.DocumentOfflineExported, "Document", prepared.AnchorId, prepared.AnchorName,
            roots == 1 ? "Sealed offline archive" : $"Sealed offline archive ({roots} roots)",
            cancellationToken: cancellationToken);
        return new EmptyResult();
    }

    // What GET streams and HEAD reports before either writes a byte: the policy gate, every anchor, the named
    // members and the filter are all resolved here, so HEAD refuses with the SAME named problem as the export.
    private async Task<(OfflineArchives.SealedArchiveRequest Request, Guid AnchorId, string AnchorName)?> PreparedRequestAsync(
        Guid documentId, string[]? member, Guid[]? anchor, string? filter, CancellationToken cancellationToken)
    {
        var tree = Documents.DocumentFilterQuery.Parse(filter);
        var primary = await GateAsync(documentId, cancellationToken);
        if (primary is null)
        {
            return null;
        }

        var additional = (anchor ?? []).Where(id => id != documentId).Distinct().ToList();
        foreach (var extra in additional)
        {
            if (await GateAsync(extra, cancellationToken) is null)
            {
                return null;
            }
        }

        var request = new OfflineArchives.SealedArchiveRequest(
            documentId, Name: null, IncludePreviews: true,
            MemberUserIds: await MembersAsync(member ?? [], cancellationToken), ExternalRecipients: [],
            ApiRoot: $"{Request.Scheme}://{Request.Host}", AdditionalAnchorIds: additional)
        { Filter = tree };
        return (request, primary.Value.Id, primary.Value.Name);
    }

    // The named members as user ids, resolved INSIDE this tenant: an address naming nobody here is refused by name, and
    // the exporter refuses one who holds no certificate (ARCHIVE_RECIPIENT_WITHOUT_CERTIFICATE).
    private async Task<List<Guid>> MembersAsync(IReadOnlyList<string> emails, CancellationToken cancellationToken)
    {
        var normalized = emails.Select(email => email.Trim().ToUpperInvariant())
            .Where(email => email.Length > 0).Distinct().ToList();
        if (normalized.Count == 0)
        {
            return [];
        }

        var found = await dbContext.Users
            .Where(user => normalized.Contains(user.NormalizedEmail!))
            .Select(user => new { user.Id, user.NormalizedEmail })
            .ToListAsync(cancellationToken);
        foreach (var email in normalized)
        {
            if (!found.Any(user => user.NormalizedEmail == email))
            {
                throw new Errors.Exceptions.OfflineArchives.ArchiveMemberNotFoundException(email);
            }
        }

        return [.. found.Select(user => user.Id)];
    }

    [HttpHead("offline-archive")]
    public async Task<IActionResult> OfflineArchiveHead(Guid documentId, [FromQuery(Name = "member")] string[]? member,
        [FromQuery(Name = "anchor")] Guid[]? anchor, [FromQuery(Name = "filter")] string? filter, CancellationToken cancellationToken)
    {
        // HEAD answers the same parameters as GET: an invalid filter, an unseen anchor, an unknown member, a
        // missing recovery certificate or signing key are refused here too — that is what lets a client tell the
        // user BEFORE the folder picker asks which subtrees to save.
        if (await PreparedRequestAsync(documentId, member, anchor, filter, cancellationToken) is not { } prepared)
        {
            return NotFound();
        }

        await sealedExporter.EnsureAvailableAsync(prepared.Request, cancellationToken);
        return Ok();
    }

    [HttpGet("offline-export")]
    public async Task<IActionResult> OfflineExport(Guid documentId, [FromQuery(Name = "filter")] string? filter, CancellationToken cancellationToken)
    {
        var tree = Documents.DocumentFilterQuery.Parse(filter);
        var anchor = await GateAsync(documentId, cancellationToken);
        if (anchor is null)
        {
            return NotFound();
        }

        // A tenant that refuses plaintext doors (ADR 0928, #2785): content as envelopes to the caller, and index data,
        // chat and annotations sealed ALWAYS on this posture (ADR 1211) — the module allowed the export in the gate.
        // A tenant whose doors do not refuse plaintext may still have the module ask for the sealed part.
        Func<Domain.Documents.DocumentVersion, CancellationToken, Task<byte[]>>? envelope = null;
        Func<string, string, CancellationToken, Task<byte[]>>? envelopeObject = null;
        Func<byte[], byte[]>? seal = null;
        Func<byte[], byte[]> Sealer(IReadOnlyList<string> certificates) =>
            bytes => enveloper.TryEnvelopeDocument(bytes, "application/json", "sealed.json", null, certificates)
                ?? throw new Errors.Exceptions.Encryption.ContentCannotBeEnvelopedException();
        var strict = await strictEnvelopes.RefusesPlaintextDoorsAsync(cancellationToken);
        var policy = await modulePolicy.ForTenantAsync(cancellationToken);
        if (strict)
        {
            var certificates = await strictEnvelopes.RequireReaderCertificatesAsync(cancellationToken);
            envelope = (version, ct) => strictEnvelopes.EnvelopeAsync(version.ObjectKey, $"{version.Id:N}{Path.GetExtension(version.ObjectKey)}", certificates, ct);
            // Preview sidecars are enveloped one page at a time, as version content is (#2785, ADR 1205).
            envelopeObject = (objectKey, fileName, ct) => strictEnvelopes.EnvelopeAsync(objectKey, fileName, certificates, ct);
            seal = Sealer(certificates);
        }
        else if (policy.SealIndexDataAndChat)
        {
            seal = Sealer(await strictEnvelopes.RequireReaderCertificatesAsync(cancellationToken));
        }

        Response.ContentType = "application/zip";
        Response.Headers.ContentDisposition = $"attachment; filename=\"offline-{documentId:N}.zip\"";
        // ZipArchive writes synchronously; allowed for this streamed body, as for the regular export.
        if (HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpBodyControlFeature>() is { } bodyControl)
        {
            bodyControl.AllowSynchronousIO = true;
        }

        await exporter.ExportAsync(
            documentId,
            new RepositoryExportFilters(null, null, null, null, ExportVersionSelection.CurrentForCaller, null) { Filter = tree },
            includePermissions: false,
            Response.Body,
            new OfflineExportAudience(
                currentUser.UserId,
                access.GetCallerRightsForManyAsync,
                Envelope: envelope,
                Seal: seal,
                Withholds: contentAudience.WithholdsFromCallerAsync,
                EnvelopeObject: envelopeObject,
                IncludePreviews: true,
                ApiRoot: $"{Request.Scheme}://{Request.Host}"),
            cancellationToken);
        await audit.RecordAsync(AuditActions.DocumentOfflineExported, "Document", anchor.Value.Id, anchor.Value.Name, "Offline export", cancellationToken: cancellationToken);
        return new EmptyResult();
    }

    [HttpHead("offline-export")]
    public async Task<IActionResult> OfflineExportHead(Guid documentId, [FromQuery(Name = "filter")] string? filter, CancellationToken cancellationToken)
    {
        _ = Documents.DocumentFilterQuery.Parse(filter);
        return await GateAsync(documentId, cancellationToken) is null ? NotFound() : Ok();
    }

    // The policy, the strict tier, and an anchor the caller may see (an unseen one is not named: 404).
    private async Task<(Guid Id, string Name)?> GateAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var allowed = await dbContext.Tenants.Where(t => t.Id == currentTenant.TenantId).Select(t => t.OfflineCacheAllowed).SingleOrDefaultAsync(cancellationToken);
        if (!allowed)
        {
            throw new OfflineExportNotAllowedException();
        }

        // A tenant that refuses plaintext doors offers the export only where its module allows it (ADR 0928).
        if (await strictEnvelopes.RefusesPlaintextDoorsAsync(cancellationToken) && !(await modulePolicy.ForTenantAsync(cancellationToken)).Allowed)
        {
            throw new OfflineExportNotAllowedOnThisTenantException();
        }

        var anchor = await dbContext.Documents.Where(d => d.Id == documentId).Select(d => new { d.Id, d.Name }).SingleOrDefaultAsync(cancellationToken);
        return anchor is not null && (await access.GetCallerRightsAsync(documentId, cancellationToken)).CanSee ? (anchor.Id, anchor.Name) : null;
    }
}
