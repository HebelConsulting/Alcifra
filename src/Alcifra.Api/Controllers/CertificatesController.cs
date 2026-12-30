using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Certificates;
using Alcifra.Api.Hypermedia;

namespace Alcifra.Api.Controllers;

/// <summary>
/// Reader-certificate enrolment (ADR 0936, moved from the Encryption Module): list your certificates, or every one for
/// an administrator who asks with <c>?holder=</c>; enrol one, for yourself where self-service is on, or for somebody
/// else as an administrator. Exists only while an active module licenses enrolment.
/// </summary>
/// <remarks>
/// The shapes are the module's, unchanged, so a client written against <c>encryption:certificates</c> reads them as
/// before; the root advertises the old rel name as an alias of <c>certificates</c> for one release.
/// </remarks>
[ApiController]
[ApiVersion("1.0")]
[Route("api/certificates")]
[Authorize]
public class CertificatesController(CertificateEnrolment enrolment, CertificateRevocation revocation, Certificates.CertificateAttestationReport attestationReport) : ControllerBase
{
    public class EnrolledResource : HypermediaResource
    {
        public Guid DocumentId { get; set; }
        public string Label { get; set; } = string.Empty;
        public string Thumbprint { get; set; } = string.Empty;
        public string Serial { get; set; } = string.Empty;

        /// <summary>The certificate's issuer: with <see cref="Serial"/>, how a sealed envelope names it (ADR 0969).</summary>
        public string? Issuer { get; set; }

        public DateTimeOffset NotAfter { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
        public string? FailsPolicy { get; set; }
        public bool Usable { get; set; }

        /// <summary>"attested", "rootNotTrusted" or "notAttested" (ADR 0963): what the key's attestation is worth here.</summary>
        public string Attestation { get; set; } = "notAttested";

        /// <summary>The name of the root the key is attested to, where it is.</summary>
        public string? AttestationRoot { get; set; }

        /// <summary>The token's serial number, as its attestation states it.</summary>
        public string? DeviceSerial { get; set; }

        /// <summary>Android key attestation only (#2575): the <c>userAuthType</c> bitmask the hardware enforced
        /// (0 when no authentication is required; null when not stated).</summary>
        public int? UserAuthType { get; set; }

        /// <summary>Android key attestation only (#2575): the <c>authTimeout</c> in seconds (0 = every use; null when
        /// not stated).</summary>
        public int? AuthTimeoutSeconds { get; set; }

        /// <summary>The certificate's subject key identifier: the other way an envelope names it (#2007).</summary>
        public string? SubjectKeyIdentifier { get; set; }

        /// <summary>Who holds it, as the listing's own rights allow (an administrator every holder, a user themself).</summary>
        public string? HolderName { get; set; }

        public string? HolderEmail { get; set; }

        /// <summary>Why it was revoked (#2278): lost, compromised, replaced, left, or the words written for Other.</summary>
        public string? RevocationReason { get; set; }

        /// <summary><c>reader</c> or <c>offlineSigning</c> (ADR 1230).</summary>
        public string Purpose { get; set; } = "reader";

        /// <summary>The device an offline-signing certificate is bound to.</summary>
        public Guid? DeviceId { get; set; }

        public string? DeviceName { get; set; }

        /// <summary>The key's algorithm and size, e.g. <c>RSA 2048</c> or <c>EC P-256</c>.</summary>
        public string? KeyAlgorithm { get; set; }

        /// <summary>The certificate's subject, as the token's certificate shows it.</summary>
        public string? Subject { get; set; }
    }

    /// <summary>A revocation (#2278): one of the reasons, or "other" with a text of its own.</summary>
    public class RevocationRequest
    {
        public string? Reason { get; set; }

        public string? Text { get; set; }
    }

    /// <summary>A key's attestation as the enrolling client read it from the token (ADR 0963).</summary>
    public class AttestationRequest
    {
        /// <summary>The attestation format; "piv" is verified today.</summary>
        public string Format { get; set; } = string.Empty;

        /// <summary>The token's certificate for the key slot, PEM.</summary>
        public string AttestationCertificatePem { get; set; } = string.Empty;

        /// <summary>The token's attestation certificate that signed it, then any further intermediates, PEM, concatenated.</summary>
        public string IntermediateCertificatePem { get; set; } = string.Empty;

        /// <summary>The key slot it was read from ("9d").</summary>
        public string? Slot { get; set; }
    }

    public class EnrolRequest
    {
        public string CertificatePem { get; set; } = string.Empty;
        public string Label { get; set; } = string.Empty;
        public string? Holder { get; set; }

        /// <summary><c>reader</c> (default) or <c>offlineSigning</c> (ADR 1230).</summary>
        public string? Purpose { get; set; }

        /// <summary>The stable device id an offline-signing certificate is bound to (ADR 1230).</summary>
        public Guid? DeviceId { get; set; }

        /// <summary>The human-readable device name an offline-signing certificate is bound to (ADR 1230).</summary>
        public string? DeviceName { get; set; }

        /// <summary>The key's attestation; required unless the tenant admits certificates without attestation (ADRs 0963, 1158).</summary>
        public AttestationRequest? Attestation { get; set; }

        /// <summary>The answered challenge, where the tenant binds by possession and the caller is no administrator (ADR 1061).</summary>
        public PossessionRequest? Possession { get; set; }

        /// <summary>The signed nonce answering a signing challenge for an offline-signing certificate (ADR 1230).</summary>
        public SigningPossessionRequest? SigningPossession { get; set; }

        /// <summary><c>hardware</c>, <c>software</c>, or left out (#385, ADR 1128): a software key needs the tenant's allowance.</summary>
        public string? KeyProtection { get; set; }

        /// <summary>The App Attest proof a SOFTWARE key must carry (#385, ADR 1129).</summary>
        public AppAttestRequest? AppAttest { get; set; }
    }

    /// <summary>The App Attest attestation object (base64 CBOR) and the challenge token it answers.</summary>
    public class AppAttestRequest
    {
        public string? Attestation { get; set; }
        public string? Token { get; set; }
    }

    /// <summary>The App Attest challenge: the nonce to hash for Apple, and the token to return with the attestation.</summary>
    public class AppAttestChallengeResource
    {
        public string Nonce { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;
    }

    /// <summary>The token a challenge answered with, and the nonce the envelope held, base64.</summary>
    public class PossessionRequest
    {
        public string Token { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
    }

    /// <summary>A signing challenge's token, its base64 nonce and the base64 signature over the nonce's bytes.</summary>
    public class SigningPossessionRequest
    {
        public string Token { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
        public string Signature { get; set; } = string.Empty;
    }

    public class ChallengeRequest
    {
        public string CertificatePem { get; set; } = string.Empty;

        /// <summary><c>reader</c> (default) or <c>offlineSigning</c>.</summary>
        public string? Purpose { get; set; }
    }

    public class ChallengeResource
    {
        /// <summary>The nonce sealed to the certificate: a CMS envelope, base64.</summary>
        public string Envelope { get; set; } = string.Empty;
        public string Token { get; set; } = string.Empty;

        /// <summary>The base64 nonce a signing key must sign (offline-signing purpose only).</summary>
        public string? Nonce { get; set; }
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? holder, CancellationToken cancellationToken)
    {

        // The holder is HONOURED, not merely a switch for "the tenant's view": `certificates list --holder` promised
        // "only this holder's" while the server ignored the value and listed everybody. Whether the caller may ask at
        // all, and what an omitted holder means, are the enrolment's rules — one place, one answer.
        var rows = await enrolment.ListAsync(holder, cancellationToken);
        var mayRevoke = await revocation.WhoseKeysMayBeRevokedAsync(cancellationToken);
        return Ok(rows.Select(row => Resource(row, mayRevoke)));
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public async Task<IActionResult> Head(CancellationToken cancellationToken)
    {
        return NoContent();
    }

    /// <summary>Every certificate in the tenant, for an administrator of enrolment (the <c>tenant-certificates</c> rel, #2302).</summary>
    [HttpGet("tenant")]
    public async Task<IActionResult> Tenant(CancellationToken cancellationToken)
    {
        if (!await enrolment.CallerAdministersAsync(cancellationToken))
        {
            return Forbid();
        }

        var rows = await enrolment.ListTenantAsync(cancellationToken);
        var mayRevoke = await revocation.WhoseKeysMayBeRevokedAsync(cancellationToken);
        return Ok(rows.Select(row => Resource(row, mayRevoke)));
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead("tenant")]
    public IActionResult TenantHead() => NoContent();

    [HttpPost]
    public async Task<IActionResult> Enrol([FromBody] EnrolRequest request, CancellationToken cancellationToken)
    {
        var evidence = request.Attestation is { } a
            ? new Infrastructure.Certificates.Attestation.AttestationEvidence(a.Format, a.AttestationCertificatePem, a.IntermediateCertificatePem, a.Slot)
            : null;
        var proof = request.Possession is { } p ? new PossessionProof(p.Token, p.Nonce) : null;
        var signingProof = request.SigningPossession is { } s ? new SigningPossessionProof(s.Token, s.Nonce, s.Signature) : null;
        var appProof = request.AppAttest is { Attestation.Length: > 0, Token.Length: > 0 } app
            ? new AppAttestProof(app.Attestation!, app.Token!)
            : null;
        var (enrolled, created) = await enrolment.EnrolAsync(
            request.CertificatePem, request.Label, request.Holder, evidence, cancellationToken, proof,
            KeyProtection(request.KeyProtection), appProof, Purpose(request.Purpose), request.DeviceId, request.DeviceName, signingProof);

        // An existing enrolment that gained its attestation is not a new resource: 200 with what it now is.
        var mayRevoke = await revocation.WhoseKeysMayBeRevokedAsync(cancellationToken);
        return created ? Created($"/api/documents/{enrolled.DocumentId}", Resource(enrolled, mayRevoke)) : Ok(Resource(enrolled, mayRevoke));
    }

    private static KeyProtection KeyProtection(string? value) =>
        value?.Trim().ToLowerInvariant() switch
        {
            null or "" => Certificates.KeyProtection.Unspecified,
            "hardware" => Certificates.KeyProtection.Hardware,
            "software" => Certificates.KeyProtection.Software,
            _ => throw new Errors.Exceptions.Certificates.CertificateKeyProtectionUnknownException(value!.Trim()),
        };

    private static Domain.Certificates.CertificatePurpose Purpose(string? value) =>
        Domain.Certificates.CertificatePurposes.TryParse(value, out var purpose)
            ? purpose
            : throw new Errors.Exceptions.Certificates.CertificatePurposeUnknownException(value?.Trim() ?? string.Empty);

    /// <summary>The freshness challenge a SOFTWARE key's App Attest attestation answers (#385, ADR 1129). Nothing is stored;
    /// the attestation that follows is audited with the enrolment.</summary>
    [HttpPost("app-attest-challenge")]
    public async Task<IActionResult> AppAttestChallenge([FromBody] ChallengeRequest request, CancellationToken cancellationToken)
    {
        var (nonce, token) = await enrolment.AppAttestChallengeAsync(request.CertificatePem, cancellationToken);
        return Ok(new AppAttestChallengeResource { Nonce = nonce, Token = token });
    }

    /// <summary>Under Possession, a member proves they hold the key by opening what this seals to it (ADR 1061). Nothing is
    /// stored, so this changes nothing to audit; the enrolment that follows is audited.</summary>
    [HttpPost("challenge")]
    public async Task<IActionResult> Challenge([FromBody] ChallengeRequest request, CancellationToken cancellationToken)
    {
        if (Purpose(request.Purpose) == Domain.Certificates.CertificatePurpose.OfflineSigning)
        {
            var (nonce, signingToken) = await enrolment.SigningChallengeAsync(request.CertificatePem, cancellationToken);
            return Ok(new ChallengeResource { Nonce = nonce, Token = signingToken });
        }

        var (envelope, token) = await enrolment.ChallengeAsync(request.CertificatePem, cancellationToken);
        return Ok(new ChallengeResource { Envelope = Convert.ToBase64String(envelope), Token = token });
    }

    /// <summary>
    /// Revokes the key (#2278, ADR 1083): its holder or a user administrator, with a reason. A transition of its own,
    /// reached by the listed key's <c>revoke</c> rel, so a holder needs no rights on the Reader certificates folder.
    /// </summary>
    [HttpPost("{documentId:guid}/revocation")]
    public async Task<IActionResult> Revoke(Guid documentId, [FromBody] RevocationRequest request, CancellationToken cancellationToken)
    {
        await revocation.RevokeAsync(documentId, request.Reason, request.Text, cancellationToken);
        // The revoked certificate's listing row (ADR 1280, issue #3085), same shape the listing returns.
        var row = await enrolment.FindVisibleAsync(documentId, cancellationToken);
        return row is null
            ? NoContent()
            : Ok(Resource(row, await revocation.WhoseKeysMayBeRevokedAsync(cancellationToken)));
    }

    private static EnrolledResource Resource(CertificateEnrolment.Listed row, Func<Guid, bool> mayRevoke) => new()
    {
        DocumentId = row.DocumentId,
        Label = row.Label,
        Thumbprint = row.Thumbprint,
        Serial = row.Serial,
        Issuer = row.Issuer,
        NotAfter = row.NotAfter,
        RevokedAt = row.RevokedAt,
        FailsPolicy = row.FailsPolicy,
        Usable = row.Usable,
        Attestation = row.Attestation,
        AttestationRoot = row.AttestationRoot,
        DeviceSerial = row.DeviceSerial,
        UserAuthType = row.UserAuthType,
        AuthTimeoutSeconds = row.AuthTimeoutSeconds,
        SubjectKeyIdentifier = row.SubjectKeyIdentifier,
        HolderName = row.HolderName,
        HolderEmail = row.HolderEmail,
        RevocationReason = row.RevocationReason,
        Purpose = Domain.Certificates.CertificatePurposes.Name(row.Purpose),
        DeviceId = row.DeviceId,
        DeviceName = row.DeviceName,
        KeyAlgorithm = row.KeyAlgorithm,
        Subject = row.Subject,
        // A revoked key offers no revoke: the rel says what the caller may do here, now (ADR 0543).
        // The row's own attestation report (#2620): what proves it and what the reader answer says, for every row.
        Links = row.RevokedAt is null && mayRevoke(row.HolderUserId)
            ? [new Link("document", $"/api/documents/{row.DocumentId}", "GET"), new Link("revoke", $"/api/certificates/{row.DocumentId}/revocation", "POST"), new Link("attestation", $"/api/certificates/{row.DocumentId}/attestation", "GET")]
            : [new Link("document", $"/api/documents/{row.DocumentId}", "GET"), new Link("attestation", $"/api/certificates/{row.DocumentId}/attestation", "GET")],
    };

    /// <summary>One certificate's attestation, proven and said (#2620): the same visibility as the listing — its holder,
    /// or an administrator of enrolment — through the row's own <c>attestation</c> rel.</summary>
    [HttpGet("{documentId:guid}/attestation")]
    public async Task<IActionResult> Attestation(Guid documentId, CancellationToken cancellationToken)
    {
        if (!(await enrolment.ListVisibleAsync(cancellationToken)).Any(r => r.DocumentId == documentId))
        {
            return NotFound();   // not yours to see, or not there: the same answer either way
        }

        if (await attestationReport.DescribeAsync(documentId, cancellationToken) is not { } report)
        {
            return NotFound();
        }

        return Ok(new AttestationReportResource
        {
            DocumentId = report.DocumentId,
            Declared = report.Declared,
            Format = report.Format,
            Outcome = report.Outcome,
            Reason = report.Reason,
            RootThumbprint = report.RootThumbprint,
            RootName = report.RootName,
            RootState = report.RootState,
            Attested = report.Attested,
            DeviceSerial = report.DeviceSerial,
            FirmwareVersion = report.FirmwareVersion,
            UserAuthType = report.UserAuthType,
            AuthTimeoutSeconds = report.AuthTimeoutSeconds,
            Verdict = report.Verdict,
            Links = [new Link("self", $"/api/certificates/{documentId}/attestation", "GET"), new Link("document", $"/api/documents/{documentId}", "GET")],
        });
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead("{documentId:guid}/attestation")]
    public IActionResult AttestationHead() => NoContent();

    public class AttestationReportResource : HypermediaResource
    {
        public Guid DocumentId { get; set; }
        public bool Declared { get; set; }
        public string? Format { get; set; }
        public string Outcome { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string? RootThumbprint { get; set; }
        public string? RootName { get; set; }
        public string RootState { get; set; } = string.Empty;
        public bool Attested { get; set; }
        public string? DeviceSerial { get; set; }
        public string? FirmwareVersion { get; set; }

        /// <summary>Android key attestation only (#2575): the <c>userAuthType</c> bitmask enforced (0 = none stated;
        /// null = not stated).</summary>
        public int? UserAuthType { get; set; }

        /// <summary>Android key attestation only (#2575): the <c>authTimeout</c> in seconds (0 = every use; null = not
        /// stated).</summary>
        public int? AuthTimeoutSeconds { get; set; }

        public string Verdict { get; set; } = string.Empty;
    }
}
