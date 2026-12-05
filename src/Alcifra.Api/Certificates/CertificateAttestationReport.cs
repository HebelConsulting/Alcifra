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
    string RootState, bool Attested, string? DeviceSerial, string? FirmwareVersion, string Verdict);

public sealed class CertificateAttestationReport(AlcifraDbContext dbContext, ICurrentTenantAccessor tenant)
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
        var trust = await AttestationTrust.ForTenantAsync(dbContext, tenantId, cancellationToken);
        var stored = await dbContext.CertificateAttestations.AsNoTracking()
            .SingleOrDefaultAsync(a => a.DocumentId == documentId, cancellationToken);
        if (stored is null)
        {
            return new AttestationReport(
                documentId, Declared: false, Format: null, Outcome: "noEvidence", Reason: string.Empty,
                RootThumbprint: null, RootName: null, RootState: CertificateEnrolment.StateName(trust.StateOf(null)),
                Attested: trust.UnattestedAllowed, DeviceSerial: null, FirmwareVersion: null,
                Verdict: trust.UnattestedAllowed
                    ? "Admitted as hardware without attestation: the key sent none, and this tenant allows that."
                    : "Not a reader key: the key sent no attestation.");
        }

        var verdict = await AttestationTrust.VerifyAsync(
            dbContext, new AttestationEvidence(stored.Format, stored.AttestationCertificatePem, stored.IntermediateCertificatePem, stored.Slot),
            leaf, cancellationToken);
        var state = trust.StateOf(verdict.RootThumbprint);
        var attested = verdict.Verified && state == AttestationState.Attested;
        var rootName = verdict.RootThumbprint is { } thumbprint ? trust.RootNames.GetValueOrDefault(thumbprint) : null;
        var verdictText = attested
            ? "A reader key: its attestation verifies to a root this tenant trusts."
            : verdict.Verified
                ? $"Not a reader key: its attestation verifies, but chains to '{rootName ?? verdict.RootThumbprint}', which is switched off for this installation or this tenant."
                    + (trust.UnattestedAllowed ? " Admitted because this tenant allows hardware without attestation." : string.Empty)
                : $"Not a reader key: its stored attestation does not verify ({verdict.Outcome}: {verdict.Reason}).";
        return new AttestationReport(
            documentId, Declared: true, Format: stored.Format, Outcome: verdict.Outcome.ToString(), Reason: verdict.Reason,
            RootThumbprint: verdict.RootThumbprint, RootName: rootName, RootState: CertificateEnrolment.StateName(state),
            Attested: attested, DeviceSerial: verdict.DeviceSerial, FirmwareVersion: verdict.FirmwareVersion, Verdict: verdictText);
    }
}
