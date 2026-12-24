using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Certificates;

/// <summary>
/// One certificate's attestation, proven and said (owner request 2026-12-05, #2620): the declared format, the verdict the
/// core's verifiers reach NOW, the root it chains to and that root's state for this tenant, and the one-sentence answer
/// the reader rule gives. The verification is <see cref="AttestationTrust"/>'s — this only tells it.
/// </summary>
/// <param name="Outcome">The verifier's outcome (verified, rootUnknown, malformed, …) or <c>noEvidence</c>.</param>
/// <param name="RootState">attested, rootNotTrusted or notAttested — the tenant's trust NOW, not at enrolment.</param>
/// <param name="Attested">Whether this certificate addresses its holder here and now.</param>
/// <param name="Verdict">One sentence a person can act on.</param>
public sealed record AttestationReport(
    Guid DocumentId, bool Declared, string? Format, string Outcome, string Reason, string? RootThumbprint, string? RootName,
    string RootState, bool Attested, string? DeviceSerial, string? FirmwareVersion, string Verdict,
    int? UserAuthType = null, int? AuthTimeoutSeconds = null);

public sealed class CertificateAttestationReport(AlcifraDbContext dbContext, ICurrentTenantAccessor tenant, IObjectStorageClient storage)
{
    /// <summary>The report for one certificate document; null when no such certificate exists in the ambient tenant.</summary>
    public async Task<AttestationReport?> DescribeAsync(Guid documentId, CancellationToken cancellationToken)
    {
        var tenantId = tenant.TenantId ?? throw new InvalidOperationException("An attestation report needs a current tenant.");
        var row = await dbContext.EnrolledCertificates.AsNoTracking()
            .SingleOrDefaultAsync(r => r.DocumentId == documentId, cancellationToken);
        if (row is null)
        {
            return null;
        }

        using var leaf = X509Certificate2.CreateFromPem(row.CertificatePem);
        var trust = await AttestationTrust.ForTenantAsync(dbContext, tenantId, storage, cancellationToken);
        var stored = await dbContext.CertificateAttestations.AsNoTracking()
            .SingleOrDefaultAsync(a => a.DocumentId == documentId, cancellationToken);
        if (stored is null)
        {
            return new AttestationReport(
                documentId, Declared: false, Format: null, Outcome: "noEvidence", Reason: string.Empty,
                RootThumbprint: null, RootName: null, RootState: CertificateEnrolment.StateName(trust.StateOf(null)),
                Attested: trust.UnattestedAllowed, DeviceSerial: null, FirmwareVersion: null,
                Verdict: trust.UnattestedAllowed
                    ? "Admitted without attestation: the key sent none, and this tenant admits certificates without attestation."
                    : "Not a reader key: the key sent no attestation.");
        }

        // A software key's stored attestation is its App Attest verdict (ADR 1129), verified once at enrolment: there is
        // no chain to re-walk and no root to name. What decides it NOW is the tenant's software allowance, read live
        // (#2739, ADR 1154), so the report says what the reader answer would do — in the same sentence an operator acts on.
        if (AttestationTrust.IsSoftwareAttestation(stored.Format))
        {
            var carriesMlKem = Alcifra.Infrastructure.Certificates.EnvelopeKeys.CarriesMlKem(leaf);
            var addressed = trust.Addresses(rootThumbprint: null, stored.Format, carriesMlKem);
            return new AttestationReport(
                documentId, Declared: true, Format: stored.Format, Outcome: "Verified",
                Reason: "the App Attest proof verified at enrolment",
                RootThumbprint: null, RootName: null, RootState: CertificateEnrolment.StateName(trust.StateOf(null, stored.Format)),
                Attested: addressed,
                DeviceSerial: stored.DeviceSerial is { Length: > 0 } serial ? serial : null,
                FirmwareVersion: stored.FirmwareVersion is { Length: > 0 } firmware ? firmware : null,
                UserAuthType: null, AuthTimeoutSeconds: null,
                Verdict: !addressed
                    ? trust.SoftwareCompositeOnly && !carriesMlKem
                        ? "Not a reader key: this tenant addresses only software keys that carry an ML-KEM half."
                        : "Not a reader key: its App Attest proof was verified at enrolment, but this tenant does not allow software keys."
                    : trust.SoftwareAllowed
                        ? "A reader key: its App Attest proof was verified at enrolment, and this tenant allows software keys."
                        : "A reader key: its App Attest proof was verified at enrolment, and this tenant admits certificates without hardware attestation.");
        }

        var verdict = await AttestationTrust.VerifyAsync(
            dbContext, new AttestationEvidence(stored.Format, stored.AttestationCertificatePem, stored.IntermediateCertificatePem, stored.Slot),
            leaf, cancellationToken);
        var state = trust.StateOf(verdict.RootThumbprint, stored.Format);
        var attested = verdict.Verified && state == AttestationState.Attested;
        var issuerTrusted = verdict.Verified && state == AttestationState.IssuerTrusted;
        var rootName = verdict.RootThumbprint is { } thumbprint ? trust.RootNames.GetValueOrDefault(thumbprint) : null;
        var verdictText = attested
            ? "A reader key: its attestation verifies to a root this tenant trusts."
            : issuerTrusted
                ? $"A reader key by ISSUER trust only: its certificate chains to '{rootName ?? verdict.RootThumbprint}', a trusted issuer root — not key attestation."
                : verdict.Verified
                    ? $"Not a reader key: its {(stored.Format == Alcifra.Infrastructure.Certificates.Attestation.IssuerChainVerifier.Format ? "chain" : "attestation")} verifies, but chains to '{rootName ?? verdict.RootThumbprint}', which is switched off for this installation or this tenant."
                        + (trust.UnattestedAllowed ? " Admitted because this tenant admits certificates without attestation." : string.Empty)
                    : $"Not a reader key: its stored attestation does not verify ({verdict.Outcome}: {verdict.Reason}).";
        return new AttestationReport(
            documentId, Declared: true, Format: stored.Format, Outcome: verdict.Outcome.ToString(), Reason: verdict.Reason,
            RootThumbprint: verdict.RootThumbprint, RootName: rootName, RootState: CertificateEnrolment.StateName(state),
            Attested: attested, DeviceSerial: verdict.DeviceSerial, FirmwareVersion: verdict.FirmwareVersion, Verdict: verdictText,
            UserAuthType: verdict.UserAuthType, AuthTimeoutSeconds: verdict.AuthTimeoutSeconds);
    }
}
