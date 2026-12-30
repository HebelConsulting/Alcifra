using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Alcifra.Api.Controllers;
using Alcifra.Api.Documents;
using Alcifra.Api.Errors.Exceptions.Certificates;
using Alcifra.Application.Abstractions;
using Alcifra.Domain.Certificates;
using Alcifra.Domain.Documents;
using Alcifra.Domain.Masks;
using Alcifra.Infrastructure.Certificates;
using Alcifra.Infrastructure.Certificates.Attestation;
using Alcifra.Infrastructure.Certificates.Policy;
using Alcifra.Infrastructure.Modules;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Certificates;

/// <summary>
/// Certificate enrolment, owned by the core (ADR 0936; moved from the Encryption Module): validate a certificate
/// against enrolment's own checks and the tenant's policy, then file it as a Certificate document in the tenant's
/// "Reader certificates" folder, where the registry projection (ADR 0935) picks it up in the same transaction.
/// </summary>
/// <remarks>
/// <b>Enrolment validates BEFORE it files.</b> A document filed first and validated later leaves the archive holding a
/// certificate a reader can see and which silently addresses nothing, so every refusal happens before anything is
/// written, and names what is wrong in terms the person who chose the file can act on.
/// </remarks>
public sealed class CertificateEnrolment(
    AlcifraDbContext dbContext,
    IObjectStorageClient storage,
    DocumentFinalizer finalizer,
    IAuditRecorder audit,
    DocumentAccessService access,
    Principals.UserAccessService users,
    ICurrentTenantAccessor tenant,
    IReadOnlyList<ModuleLoader.LoadedModule> modules,
    EnrolmentAttestation attestation,
    CertificatePossessionChallenge possession,
    CertificateSigningChallenge signingChallenge,
    CertificateAppAttestChallenge appAttest,
    IConfiguration configuration,
    ILogger<CertificateEnrolment> logger)
{
    /// <summary>An enrolled certificate as the listing shows it.</summary>
    /// <param name="Usable">Whether it addresses its holder now: valid, not revoked, and accepted by the tenant's attestation rules.</param>
    /// <param name="Attestation">"attested", "issuerTrusted", "rootNotTrusted" or "notAttested" (ADRs 0963, 1172).</param>
    /// <param name="AttestationRoot">What the key is attested by: the root's name, or "App Attest" for a software key (ADR 1154).</param>
    /// <param name="DeviceSerial">The token's serial number, as its attestation states it.</param>
    /// <param name="UserAuthType">Android key attestation only: the <c>userAuthType</c> bitmask the hardware enforced
    /// (0 when no authentication is required; null when not stated).</param>
    /// <param name="AuthTimeoutSeconds">Android key attestation only: the <c>authTimeout</c> in seconds (0 = every use;
    /// null when not stated).</param>
    public sealed record Listed(
        Guid DocumentId, string Label, string Thumbprint, string Serial, DateTimeOffset NotAfter, DateTimeOffset? RevokedAt,
        bool Usable, string? FailsPolicy, string Attestation = "notAttested", string? AttestationRoot = null, string? DeviceSerial = null,
        string? Issuer = null, string? SubjectKeyIdentifier = null, string? HolderName = null, string? HolderEmail = null,
        string? RevocationReason = null, Guid HolderUserId = default, int? UserAuthType = null, int? AuthTimeoutSeconds = null,
        CertificatePurpose Purpose = CertificatePurpose.Reader, Guid? DeviceId = null, string? DeviceName = null,
        string? KeyAlgorithm = null, string? Subject = null);

    private Guid TenantId => tenant.TenantId ?? throw new InvalidOperationException("Certificate enrolment needs a current tenant.");

    /// <summary>Whether the caller administers enrolment: enrols for others and sets the policy.</summary>
    public Task<bool> CallerAdministersAsync(CancellationToken cancellationToken) => access.CanAdministerModulesAsync(cancellationToken);

    /// <summary>
    /// The certificates a listing shows: the caller's own, or a named holder's (an administrator's question).
    /// </summary>
    /// <remarks>
    /// <b>No holder means the caller's own, administrator or not</b> (#2302). It used to mean the whole tenant for an
    /// administrator, and every client reads "my keys" here: *My keys* listed colleagues' keys, and ADR 0969's own-keys
    /// rule admitted a colleague's token for an administrator. The tenant's are asked for explicitly (<see cref="ListTenantAsync"/>).
    /// </remarks>
    /// <param name="holder">
    /// A holder's e-mail, or null/empty for "mine". A holder that is not a user here answers nothing rather than refusing:
    /// the CLI's <c>--holder</c> promised a filter that the server did not implement, and an empty answer is the honest one
    /// for somebody who is not enrolled.
    /// </param>
    public async Task<IReadOnlyList<Listed>> ListAsync(string? holder, CancellationToken cancellationToken)
    {
        var query = dbContext.EnrolledCertificates.AsNoTracking();
        if (holder is { Length: > 0 })
        {
            // Asking for somebody else's certificates is an administrator's question: one who administers enrolment, or
            // one who manages users, whose Users tab lists a person's keys to revoke them (#2278). Anyone else gets an
            // empty answer rather than a refusal, as the module always answered.
            if (!await CallerAdministersAsync(cancellationToken) && !await users.CanManageUsersAsync(cancellationToken))
            {
                return [];
            }

            if (await dbContext.UserNamedByAsync(holder, cancellationToken) is not { } holderUserId)
            {
                return [];
            }

            query = query.Where(c => c.UserId == holderUserId);
        }
        else
        {
            var userId = access.GetCallerIdentity().UserId;
            query = query.Where(c => c.UserId == userId);
        }

        return await ListedAsync(query, cancellationToken);
    }

    /// <summary>
    /// Every certificate in the tenant, for an administrator of enrolment (the <c>tenant-certificates</c> rel, #2302);
    /// nothing for anybody else, as a named holder answers.
    /// </summary>
    public async Task<IReadOnlyList<Listed>> ListTenantAsync(CancellationToken cancellationToken) =>
        await CallerAdministersAsync(cancellationToken)
            ? await ListedAsync(dbContext.EnrolledCertificates.AsNoTracking(), cancellationToken)
            : [];

    /// <summary>
    /// What the caller may see of the tenant's certificates: every one for an administrator of enrolment, their own
    /// otherwise. For the server's own reads that name holders (a seal inspection, the answer to an enrolment), never for
    /// a client's "my keys".
    /// </summary>
    public async Task<IReadOnlyList<Listed>> ListVisibleAsync(CancellationToken cancellationToken) =>
        await CallerAdministersAsync(cancellationToken)
            ? await ListTenantAsync(cancellationToken)
            : await ListAsync(holder: null, cancellationToken);

    /// <summary>One certificate's listed row for a caller who may have just revoked it (ADR 1280).</summary>
    public async Task<Listed?> FindVisibleAsync(Guid documentId, CancellationToken cancellationToken)
    {
        if ((await ListVisibleAsync(cancellationToken)).FirstOrDefault(r => r.DocumentId == documentId) is { } visible)
        {
            return visible;
        }

        // A user administrator may revoke a key outside their own visible set; resolve its holder and ask the
        // listing that admits a holder filter.
        var holderUserId = await dbContext.EnrolledCertificates.AsNoTracking()
            .Where(c => c.DocumentId == documentId)
            .Select(c => (Guid?)c.UserId)
            .SingleOrDefaultAsync(cancellationToken);
        if (holderUserId is not { } holderId)
        {
            return null;
        }

        var email = await dbContext.Users.AsNoTracking()
            .Where(u => u.Id == holderId)
            .Select(u => u.Email)
            .SingleOrDefaultAsync(cancellationToken);
        return email is null
            ? null
            : (await ListAsync(email, cancellationToken)).FirstOrDefault(r => r.DocumentId == documentId);
    }

    private async Task<IReadOnlyList<Listed>> ListedAsync(IQueryable<Domain.Certificates.EnrolledCertificate> query, CancellationToken cancellationToken)
    {
        var rows = await query.ToListAsync(cancellationToken);
        var policy = await CurrentPolicyAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        // The policy was just read, so the software allowance comes from it rather than from a second read of the
        // same document. The FORMAT is what a software key's addressability is decided by (ADR 1154).
        var trust = await AttestationTrust.ForTenantAsync(dbContext, TenantId, cancellationToken: cancellationToken);
        trust = trust with { SoftwareAllowed = policy.PhoneKeySoftwareAllowed };
        var ids = rows.Select(r => r.DocumentId).ToList();
        var attestations = await dbContext.CertificateAttestations.AsNoTracking().Where(a => ids.Contains(a.DocumentId))
            .ToDictionaryAsync(a => a.DocumentId, a => new
            {
                a.Format,
                a.DeviceSerial,
                a.UserAuthType,
                a.AuthTimeoutSeconds,
            }, cancellationToken);
        string? FormatOf(Guid documentId) => attestations.GetValueOrDefault(documentId)?.Format;

        // Who holds each one (#2007): the listing already shows only what the caller may see (an administrator every
        // holder, a user their own), so naming the holder reveals nothing more, and lets `inspect` say who can open a file.
        var holderIds = rows.Select(r => r.UserId).Distinct().ToList();
        var holders = await dbContext.Users.AsNoTracking().Where(u => holderIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new { u.DisplayName, u.Email }, cancellationToken);
        return [.. rows
            .OrderByDescending(r => r.NotAfter)
            .ThenBy(r => r.Thumbprint, StringComparer.Ordinal)
            .Select(r => new Listed(
                r.DocumentId, r.Label, r.Thumbprint, r.Serial, r.NotAfter, r.RevokedAt,
                r.RevokedAt is null && r.NotBefore <= now && r.NotAfter > now && trust.Addresses(r.AttestationRootThumbprint, FormatOf(r.DocumentId),
                    Alcifra.Infrastructure.Certificates.EnvelopeKeys.CarriesMlKem(r.CertificatePem)),
                PolicyEnforcement.RefusalForEnrolled(policy, r.CertificatePem),
                StateName(trust.StateOf(r.AttestationRootThumbprint, FormatOf(r.DocumentId))),
                AttestationNameOf(r.AttestationRootThumbprint, FormatOf(r.DocumentId), trust),
                attestations.GetValueOrDefault(r.DocumentId)?.DeviceSerial is { Length: > 0 } serial ? serial : null,
                IssuerOf(r.CertificatePem),
                SubjectKeyIdentifierOf(r.CertificatePem),
                holders.GetValueOrDefault(r.UserId)?.DisplayName,
                holders.GetValueOrDefault(r.UserId)?.Email,
                r.RevocationReason,
                r.UserId,
                attestations.GetValueOrDefault(r.DocumentId)?.UserAuthType,
                attestations.GetValueOrDefault(r.DocumentId)?.AuthTimeoutSeconds,
                r.Purpose,
                r.DeviceId,
                r.DeviceName,
                KeyAlgorithmOf(r.CertificatePem),
                SubjectOf(r.CertificatePem)))];
    }

    // What a person reads as the attestation's author: the root's name for a hardware certificate; App Attest for a
    // software key, whose chain ends at Apple's pinned root that no tenant switch names (#2739, ADR 1154).
    private static string? AttestationNameOf(string? rootThumbprint, string? format, AttestationTrust trust) =>
        rootThumbprint is { } root ? trust.RootNames.GetValueOrDefault(root)
        : AttestationTrust.IsSoftwareAttestation(format) ? AppAttestVerifier.DisplayName
        : null;

    /// <summary>An enrolled certificate as an envelope names its recipient, with the label its holder knows it by.</summary>
    public sealed record OwnKey(string Issuer, string Serial, string Label);

    /// <summary>
    /// The certificates enrolled for THIS user, usable or not — whoever asks (ADR 0969's enrolled set; #1943).
    /// </summary>
    /// <remarks>
    /// Not <see cref="ListAsync"/>: an administrator who names no holder is answered with the whole tenant there, and the
    /// clients took that answer for "my keys" — so in an administrator's session every colleague's key was admitted, the
    /// case ADR 0969 exists to prevent (crypt@'s card opened the Demo logins in florian@'s session, 2026-10-27). A row
    /// whose certificate does not parse cannot be matched and is left out.
    /// </remarks>
    public async Task<IReadOnlyList<OwnKey>> OwnAsync(Guid userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.EnrolledCertificates.AsNoTracking()
            .Where(c => c.UserId == userId && c.Purpose == CertificatePurpose.Reader)
            .OrderBy(c => c.Label)
            .Select(c => new { c.CertificatePem, c.Serial, c.Label })
            .ToListAsync(cancellationToken);
        return [.. rows
            .Select(r => (Issuer: IssuerOf(r.CertificatePem), r.Serial, r.Label))
            .Where(r => r.Issuer is not null)
            .Select(r => new OwnKey(r.Issuer!, r.Serial, r.Label))];
    }

    /// <summary>
    /// The certificate's issuer as .NET formats it — with the serial, how an envelope names its recipient — so a client can
    /// tell "sealed to a key of yours that is not here" from "sealed for other keys" (ADR 0969). Read from the stored
    /// certificate at listing time, so no column is needed; null for one that does not parse.
    /// </summary>
    // The other way an envelope names its recipient (an ECDH recipient often is named so): null where the certificate
    // carries no subject key identifier.
    private static string? SubjectKeyIdentifierOf(string certificatePem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(certificatePem);
            return certificate.Extensions.OfType<X509SubjectKeyIdentifierExtension>().FirstOrDefault()?.SubjectKeyIdentifier;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? IssuerOf(string certificatePem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(certificatePem);
            return certificate.Issuer;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? KeyAlgorithmOf(string certificatePem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(certificatePem);
            return Alcifra.Presentation.CertificateKeyType.Describe(certificate);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string? SubjectOf(string certificatePem)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(certificatePem);
            return certificate.Subject;
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    /// <summary>The wire name of an attestation state, as the listing carries it.</summary>
    public static string StateName(AttestationState state) => state switch
    {
        AttestationState.Attested => "attested",
        AttestationState.IssuerTrusted => "issuerTrusted",
        AttestationState.RootNotTrusted => "rootNotTrusted",
        _ => "notAttested",
    };

    /// <summary>
    /// Validates and files one certificate, with its key's attestation where one is sent (ADR 0963); returns what the
    /// listing would show for it, and whether a NEW enrolment was filed (false: evidence was added to an existing one).
    /// Every refusal is audited, by code and holder, never with the certificate.
    /// </summary>
    public async Task<(Listed Enrolled, bool Created)> EnrolAsync(
        string certificatePem, string? label, string? holder, AttestationEvidence? evidence, CancellationToken cancellationToken,
        PossessionProof? proof = null, KeyProtection keyProtection = KeyProtection.Unspecified, AppAttestProof? appAttestProof = null,
        CertificatePurpose purpose = CertificatePurpose.Reader, Guid? deviceId = null, string? deviceName = null,
        SigningPossessionProof? signingProof = null)
    {
        try
        {
            return await EnrolCheckedAsync(certificatePem, label, holder, evidence, proof, keyProtection, appAttestProof,
                purpose, deviceId, deviceName, signingProof, cancellationToken);
        }
        catch (CertificateException refusal) when (refusal is not CertificateAlreadyEnrolledException)
        {
            await audit.RecordAsync(AuditActions.CertificateEnrolmentRefused, "Certificate", null, holder is { Length: > 0 } ? holder : "self",
                refusal.ErrorCode, cancellationToken: cancellationToken);
            throw;
        }
    }

    /// <summary>
    /// The freshness challenge of the App Attest gate (#385, ADR 1129): the nonce the client hashes for Apple, and the
    /// token to return with the attestation. The same self-service door the possession challenge answers: the caller
    /// enrols its own key, or administers enrolment.
    /// </summary>
    public async Task<(string Nonce, string Token)> AppAttestChallengeAsync(string certificatePem, CancellationToken cancellationToken)
    {
        if (access.GetCallerIdentity().UserId is not { } userId)
        {
            throw new CertificateNotYoursToEnrolException();
        }

        if (!await CallerAdministersAsync(cancellationToken)
            && !await SelfServiceEnabledAsync(CertificatePurpose.Reader, cancellationToken))
        {
            throw new CertificateSelfServiceDisabledException();
        }

        var checkedPem = EnrolmentPolicy.Check(certificatePem, CertificatePurpose.Reader);
        if (!checkedPem.Ok)
        {
            throw new CertificateRefusedException(checkedPem.Refusal!);
        }

        using var leaf = checkedPem.Leaf!;
        return appAttest.Issue(TenantId, userId, leaf);
    }

    /// <summary>
    /// The challenge a member answers to enrol their own certificate under Possession (ADR 1061): the nonce sealed to it, and
    /// the token to return. Under the rules enrolling itself goes by; nothing is stored.
    /// </summary>
    public async Task<(byte[] Envelope, string Token)> ChallengeAsync(string certificatePem, CancellationToken cancellationToken) =>
        await ChallengeAsync(certificatePem, CertificatePurpose.Reader, cancellationToken);

    /// <summary>The reader-envelope challenge for <paramref name="purpose"/> — reader only: a signing key cannot open one.</summary>
    public async Task<(byte[] Envelope, string Token)> ChallengeAsync(string certificatePem, CertificatePurpose purpose, CancellationToken cancellationToken)
    {
        if (purpose != CertificatePurpose.Reader)
        {
            throw new CertificateRefusedException("An offline-signing certificate cannot open an envelope challenge; use the signing challenge.");
        }

        if (access.GetCallerIdentity().UserId is not { } userId)
        {
            throw new CertificateNotYoursToEnrolException();
        }

        if (!await CallerAdministersAsync(cancellationToken)
            && !await SelfServiceEnabledAsync(CertificatePurpose.Reader, cancellationToken))
        {
            throw new CertificateSelfServiceDisabledException();
        }

        if ((await CurrentPolicyAsync(cancellationToken)).EffectiveBinding != CertificateBinding.Possession)
        {
            throw new CertificateChallengeNotNeededException();
        }

        var checkedPem = EnrolmentPolicy.Check(certificatePem, CertificatePurpose.Reader);
        if (!checkedPem.Ok)
        {
            throw new CertificateRefusedException(checkedPem.Refusal!);
        }

        using var leaf = checkedPem.Leaf!;
        return possession.Issue(TenantId, userId, leaf);
    }

    /// <summary>
    /// The signing challenge for an OFFLINE-SIGNING certificate (ADR 1230): a random nonce the caller signs with the
    /// signing key. Needed under Possession binding, exactly like the reader challenge.
    /// </summary>
    public async Task<(string Nonce, string Token)> SigningChallengeAsync(string certificatePem, CancellationToken cancellationToken)
    {
        if (access.GetCallerIdentity().UserId is not { } userId)
        {
            throw new CertificateNotYoursToEnrolException();
        }

        if (!await CallerAdministersAsync(cancellationToken)
            && !await SelfServiceEnabledAsync(CertificatePurpose.OfflineSigning, cancellationToken))
        {
            throw new CertificateSelfServiceDisabledException();
        }

        if ((await CurrentPolicyAsync(cancellationToken)).EffectiveBinding != CertificateBinding.Possession)
        {
            throw new CertificateChallengeNotNeededException();
        }

        var checkedPem = EnrolmentPolicy.Check(certificatePem, CertificatePurpose.OfflineSigning);
        if (!checkedPem.Ok)
        {
            throw new CertificateRefusedException(checkedPem.Refusal!);
        }

        using var leaf = checkedPem.Leaf!;
        return signingChallenge.Issue(TenantId, userId, leaf);
    }

    private async Task<bool> SelfServiceEnabledAsync(CertificatePurpose purpose, CancellationToken cancellationToken) =>
        await dbContext.Tenants
            .Where(t => t.Id == TenantId)
            .Select(t => purpose == CertificatePurpose.OfflineSigning
                ? t.CertificateOfflineSigningSelfServiceEnabled
                : t.CertificateSelfServiceEnabled)
            .SingleAsync(cancellationToken);

    private async Task<(Listed Enrolled, bool Created)> EnrolCheckedAsync(
        string certificatePem, string? label, string? holder, AttestationEvidence? evidence, PossessionProof? proof,
        KeyProtection keyProtection, AppAttestProof? appAttestProof, CertificatePurpose purpose, Guid? deviceId, string? deviceName,
        SigningPossessionProof? signingProof, CancellationToken cancellationToken)
    {
        var admin = await CallerAdministersAsync(cancellationToken);
        var forSomebodyElse = holder is { Length: > 0 };
        if (forSomebodyElse && !admin)
        {
            throw new CertificateNotYoursToEnrolException();
        }

        if (!forSomebodyElse && !admin && !await SelfServiceEnabledAsync(purpose, cancellationToken))
        {
            throw new CertificateSelfServiceDisabledException();
        }

        if (purpose == CertificatePurpose.OfflineSigning
            && (deviceId is not { } signedDevice || signedDevice == Guid.Empty || string.IsNullOrWhiteSpace(deviceName)))
        {
            throw new CertificateOfflineSigningDeviceRequiredException();
        }

        if (purpose == CertificatePurpose.OfflineSigning && deviceName!.Trim().Length > 500)
        {
            throw new CertificateRefusedException("An offline-signing device name may be at most 500 characters long.");
        }

        // Possession (ADRs 1017 and 1061): without a proof that the caller holds the key, only an administrator says whose
        // it is. The proof itself is checked below, against the certificate actually being enrolled.
        var policy = await CurrentPolicyAsync(cancellationToken);

        if (purpose == CertificatePurpose.OfflineSigning && keyProtection == KeyProtection.Software)
        {
            throw new CertificateRefusedException("An offline-signing key must be held by the device's secure hardware or keystore; software keys are not enrolled for offline signing.");
        }

        // Software keys are the ADMIN's decision (#385, ADR 1128): a key that can be exported from the device is refused
        // unless the tenant allowed it. An unspecified key is not judged — clients older than the field say nothing.
        if (purpose == CertificatePurpose.Reader && keyProtection == KeyProtection.Software && !policy.PhoneKeySoftwareAllowed)
        {
            throw new CertificateSoftwareKeyRefusedException();
        }
        var needsProof = policy.EffectiveBinding == CertificateBinding.Possession && !admin;
        if (needsProof && (purpose == CertificatePurpose.OfflineSigning ? signingProof is null : proof is null))
        {
            throw new CertificatePossessionNeedsAdministratorException();
        }

        var checkedPem = EnrolmentPolicy.Check(certificatePem, purpose);
        if (!checkedPem.Ok)
        {
            throw new CertificateRefusedException(checkedPem.Refusal!);
        }

        using var leaf = checkedPem.Leaf!;
        var userId = access.GetCallerIdentity().UserId;

        // A SOFTWARE key must prove it comes from our iOS app on genuine Apple hardware (#385, ADR 1129): the challenge
        // the server issued, verified against the pinned App Attestation root. The tenant switch alone is not the whole
        // concession — this binds it to the app and the device.
        Domain.Certificates.CertificateAttestation? softwareAttestation = null;
        if (keyProtection == KeyProtection.Software)
        {
            if (appAttestProof is null || userId is not { } attestedUser)
            {
                throw new CertificateAppAttestRequiredException();
            }

            var nonce = appAttest.Verify(appAttestProof, TenantId, attestedUser, leaf);
            byte[] objectBytes;
            try
            {
                objectBytes = Convert.FromBase64String(appAttestProof.Attestation);
            }
            catch (FormatException)
            {
                throw new CertificateAppAttestRefusedException("the attestation is not base64");
            }

            // Get<string[]>() reads an INDEXED section (…__0) and answers null for a single env value — the walk's
            // "accepts no App Attest app id" with the variable plainly set (measured 2026-12-03). All three spellings
            // work: indexed, one value, or a comma list.
            var allowedAppIds = configuration.GetSection("AppAttest:AllowedAppIds").Get<string[]>()
                ?? (configuration["AppAttest:AllowedAppIds"]
                    ?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } listed
                        ? listed
                        : []);
            var verdict = AppAttestVerifier.Verify(objectBytes, nonce, allowedAppIds);
            if (!verdict.Verified)
            {
                throw new CertificateAppAttestRefusedException(verdict.Reason);
            }

            // The verdict IS this key's attestation (ADR 1129), so it is PERSISTED as the enrolment's attestation row
            // (#2739, ADR 1154): the format names the verifier, and the chain columns stay empty because App Attest
            // proves the app instance rather than a token — the row records that the proof passed. The reader answer
            // addresses the key by that format while the tenant allows software keys; switching the allowance off
            // takes it out at once, as switching a root off does.
            softwareAttestation = new Domain.Certificates.CertificateAttestation
            {
                TenantId = TenantId,
                Format = AppAttestVerifier.Format,
                AttestationCertificatePem = string.Empty,
                IntermediateCertificatePem = string.Empty,
                DeviceSerial = string.Empty,   // App Attest states no device serial
                FirmwareVersion = string.Empty,
                Slot = string.Empty,
                CreatedAt = DateTimeOffset.UtcNow,
            };
        }
        if (needsProof)
        {
            if (userId is not { } provingUser)
            {
                throw new CertificateNotYoursToEnrolException();
            }

            if (purpose == CertificatePurpose.OfflineSigning)
            {
                signingChallenge.Verify(signingProof!, TenantId, provingUser, leaf);
            }
            else
            {
                possession.Verify(proof!, TenantId, provingUser, leaf);
            }
        }

        var holderAddress = forSomebodyElse
            ? holder!
            : await dbContext.Users.Where(u => u.Id == userId).Select(u => u.Email).SingleOrDefaultAsync(cancellationToken);
        if (holderAddress is not { Length: > 0 })
        {
            throw new CertificateHolderMissingException();
        }

        var holderId = await HolderIdAsync(holderAddress, forSomebodyElse, userId, cancellationToken);
        if (PolicyEnforcement.Refusal(policy, leaf, holderAddress, certificatePem,
                await IdentityAliasesAsync(holderId, cancellationToken)) is { } policyRefusal)
        {
            throw new CertificatePolicyRefusedException(policyRefusal);
        }

        var thumbprint = Convert.ToHexString(SHA256.HashData(leaf.RawData));
        // Only an UNREVOKED enrolment stands in the way (#2317): a revoked one stays in history, and the same certificate may be
        // enrolled again beside it, for its holder or somebody else (owner, 2026-11-11).
        var existing = await dbContext.EnrolledCertificates.AsNoTracking()
            .FirstOrDefaultAsync(c => c.Thumbprint == thumbprint && c.RevokedAt == null, cancellationToken);
        if (existing is not null && existing.Purpose != purpose)
        {
            throw new CertificateKeyPurposeConflictException();
        }

        // THE WAY BACK for a key enrolled before attestation was required (ADR 0963): the same key, enrolled again with its
        // attestation, by its holder (where self-service is on) or an administrator, gains the evidence. No new key, no new
        // document, and nothing an administrator has to do for a holder who can do it themselves.
        if (existing is not null && evidence is not null
            && !await dbContext.CertificateAttestations.AnyAsync(a => a.DocumentId == existing.DocumentId, cancellationToken)
            && holderId == existing.UserId)
        {
            return (await AttestExistingAsync(existing, evidence, leaf, cancellationToken), false);
        }

        if (existing is not null)
        {
            throw new CertificateAlreadyEnrolledException(existing.UserId == userId
                ? $"This certificate is already enrolled as '{existing.Label}'. Enrolling it again would change nothing."
                : "This certificate is already enrolled for somebody else in this tenant. One key cannot be held by two "
                    + "readers; if that is genuinely the intent, the existing enrolment has to be revoked first.");
        }

        // One key, one holder, whatever the binding (ADR 1017): the same key under ANOTHER certificate is as much the same
        // key as the same certificate is, and two readers holding it would each read what is sealed to the other.
        if (await KeyHeldByAnotherAsync(leaf, holderId, cancellationToken))
        {
            throw new CertificateAlreadyEnrolledException(
                "This key is already enrolled for somebody else in this tenant, under another certificate. One key cannot "
                + "be held by two readers; if that is genuinely the intent, the existing enrolment has to be revoked first.");
        }

        // Key separation runs in BOTH directions: a reader certificate sharing its key with an enrolled signing
        // certificate is as much dual use as the reverse.
        if (await KeyUsedForOtherPurposeAsync(leaf, purpose, cancellationToken))
        {
            throw new CertificateKeyPurposeConflictException();
        }

        if (purpose == CertificatePurpose.OfflineSigning
            && holderId is { } deviceOwner && deviceId is { } boundDevice
            && await dbContext.EnrolledCertificates.AnyAsync(
                c => c.UserId == deviceOwner && c.RevokedAt == null && c.Purpose == CertificatePurpose.OfflineSigning
                    && c.DeviceId == boundDevice,
                cancellationToken))
        {
            throw new CertificateOfflineSigningDeviceTakenException();
        }

        await EnsureRoomAsync(purpose, holderId, cancellationToken);

        // A SOFTWARE key's attestation is the App Attest proof verified above (#385, ADR 1129): the hardware gate
        // (ADR 0963) asks for evidence a software key can never have, so applying it here refused every such key
        // with CERTIFICATE_NOT_ATTESTED although its verdict had passed (device walk, 2026-12-10). The gate still
        // governs every other key; the software row is the one built above.
        var evidenceRow = keyProtection == KeyProtection.Software
            ? softwareAttestation
            : await attestation.DecideAsync(evidence, leaf, cancellationToken);
        var evidenceText = evidenceRow switch
        {
            null => "no attestation",
            { DeviceSerial.Length: > 0 } => $"attestation of token {evidenceRow.DeviceSerial}",
            _ => $"attestation ({evidenceRow.Format})",
        };
        var detail = purpose == CertificatePurpose.OfflineSigning
            ? $"Holder {holderAddress}, thumbprint {thumbprint}, offline signing on device {deviceId} ({deviceName!.Trim()}), {evidenceText}"
            : $"Holder {holderAddress}, thumbprint {thumbprint}, {evidenceText}";
        return (await FileEnrolmentAsync(certificatePem, leaf, thumbprint, label, holderAddress, access.GetCallerIdentity(),
            detail, cancellationToken, evidenceRow, purpose, deviceId, deviceName?.Trim()), true);
    }

    // The core's own tier (#1970 slice 4): without a licensing module, a holder keeps at most two unrevoked READER certificates.
    // Offline-signing certificates are separate keys and not counted against that allowance (ADR 1230) — nor does a full
    // reader allowance block enrolling one: the limit is checked for reader enrolments only.
    private async Task EnsureRoomAsync(CertificatePurpose purpose, Guid? holderId, CancellationToken cancellationToken)
    {
        if (purpose != CertificatePurpose.Reader)
        {
            return;
        }

        if (holderId is { } id
            && await CertificateEnrolmentLicence.PerUserLimitAsync(dbContext, modules, DateTimeOffset.UtcNow, cancellationToken) is { } limit
            && await dbContext.EnrolledCertificates.CountAsync(
                c => c.UserId == id && c.RevokedAt == null && c.Purpose == CertificatePurpose.Reader, cancellationToken) >= limit)
        {
            throw new CertificateLimitReachedException(limit);
        }
    }

    // Whether this public key is enrolled unrevoked for a DIFFERENT purpose (ADR 1230): one key pair cannot be both an
    // envelope reader and a signing key, even under two certificates and even for the same holder.
    private async Task<bool> KeyUsedForOtherPurposeAsync(X509Certificate2 leaf, CertificatePurpose purpose, CancellationToken cancellationToken)
    {
        var key = leaf.PublicKey.ExportSubjectPublicKeyInfo();
        var others = await dbContext.EnrolledCertificates.AsNoTracking()
            .Where(c => c.Purpose != purpose && c.RevokedAt == null)
            .Select(c => c.CertificatePem)
            .ToListAsync(cancellationToken);
        return others.Any(pem => SameKey(pem, key));
    }

    // Whether another user in the tenant holds an unrevoked enrolment of this public key. Read from the stored
    // certificates rather than a column: an enrolment table is small, and nothing has to be migrated for it.
    private async Task<bool> KeyHeldByAnotherAsync(X509Certificate2 leaf, Guid? holderId, CancellationToken cancellationToken)
    {
        var key = leaf.PublicKey.ExportSubjectPublicKeyInfo();
        var others = await dbContext.EnrolledCertificates.AsNoTracking()
            .Where(c => c.UserId != holderId && c.RevokedAt == null)
            .Select(c => c.CertificatePem)
            .ToListAsync(cancellationToken);
        return others.Any(pem => SameKey(pem, key));
    }

    private static bool SameKey(string pem, byte[] key)
    {
        try
        {
            using var certificate = X509Certificate2.CreateFromPem(pem);
            return certificate.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException)
        {
            return false;   // an unreadable stored certificate addresses nobody, so it holds no key either
        }
    }

    private async Task<Guid?> HolderIdAsync(string holderAddress, bool forSomebodyElse, Guid? callerId, CancellationToken cancellationToken) =>
        forSomebodyElse ? await dbContext.UserNamedByAsync(holderAddress, cancellationToken) : callerId;

    // The holder's confirmed identity aliases, which Strict binding accepts beside their own address (ADR 1015).
    private async Task<IReadOnlyCollection<string>> IdentityAliasesAsync(Guid? userId, CancellationToken cancellationToken) =>
        userId is { } id
            ? await dbContext.UserIdentityAliases.Where(a => a.UserId == id && a.ConfirmedAt != null).Select(a => a.Address).ToListAsync(cancellationToken)
            : [];

    // Adds the evidence to an enrolment that had none; the projection re-derives its root in the same save.
    private async Task<Listed> AttestExistingAsync(
        Domain.Certificates.EnrolledCertificate existing, AttestationEvidence evidence, X509Certificate2 leaf, CancellationToken cancellationToken)
    {
        var row = await attestation.DecideAsync(evidence, leaf, cancellationToken)
            ?? throw new InvalidOperationException("Evidence was sent, so the decision returns its row or refuses.");
        row.DocumentId = existing.DocumentId;
        dbContext.CertificateAttestations.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);

        await audit.RecordAsync(AuditActions.CertificateAttestationAdded, "Document", existing.DocumentId, existing.Label,
            $"Thumbprint {existing.Thumbprint}, attestation of token {row.DeviceSerial}", cancellationToken: cancellationToken);
        logger.LogInformation("Added the attestation of token {DeviceSerial} to enrolled certificate {Thumbprint}", row.DeviceSerial, existing.Thumbprint);
        return (await ListVisibleAsync(cancellationToken)).Single(l => l.DocumentId == existing.DocumentId);
    }


    /// <summary>
    /// Files a checked certificate as a Certificate document in the "Reader certificates" folder, as
    /// <paramref name="creator"/>, and records it: what an enrolment and the carry-over of a user's own certificate
    /// (#1839) both do, so the filing exists once.
    /// </summary>
    private async Task<Listed> FileEnrolmentAsync(
        string certificatePem, X509Certificate2 leaf, string thumbprint, string? label, string holderAddress,
        (Guid? UserId, Guid? ServiceAccountId) creator, string auditDetail, CancellationToken cancellationToken,
        Domain.Certificates.CertificateAttestation? evidence = null, CertificatePurpose purpose = CertificatePurpose.Reader,
        Guid? deviceId = null, string? deviceName = null)
    {
        var notBefore = new DateTimeOffset(leaf.NotBefore.ToUniversalTime(), TimeSpan.Zero);
        var notAfter = new DateTimeOffset(leaf.NotAfter.ToUniversalTime(), TimeSpan.Zero);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Holder"] = holderAddress,
            ["Label"] = label is { Length: > 0 } ? label : leaf.GetNameInfo(X509NameType.SimpleName, false),
            ["Subject"] = leaf.Subject,
            ["Issuer"] = leaf.Issuer,
            ["Thumbprint"] = thumbprint,
            ["Serial"] = leaf.SerialNumber.ToUpperInvariant(),
            ["Valid from"] = Instant(notBefore),
            ["Valid until"] = Instant(notAfter),
            [WellKnownMaskIds.CertificateFields.Purpose] = CertificatePurposes.Name(purpose),
        };
        if (purpose == CertificatePurpose.OfflineSigning && deviceId is { } id)
        {
            fields[WellKnownMaskIds.CertificateFields.DeviceId] = id.ToString();
            fields[WellKnownMaskIds.CertificateFields.DeviceName] = deviceName ?? string.Empty;
        }

        Document document;
        var owned = dbContext.Database.CurrentTransaction is null ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        await using (owned)
        {
            var folder = await ReaderCertificateFolder.FindOrCreateAsync(dbContext, TenantId, creator, cancellationToken)
                ?? throw new CertificateFolderNotConfiguredException();
            document = await FileAsync(folder.Id, WellKnownMaskIds.Certificate,
                await FreeNameAsync(folder.Id, $"{fields["Label"]} ({thumbprint[..16]})", cancellationToken),
                Encoding.UTF8.GetBytes(certificatePem), ".pem", "application/x-pem-file", creator, cancellationToken);
            // The evidence in the same save as the fields, so the projection that save triggers derives the root from it.
            if (evidence is not null)
            {
                evidence.DocumentId = document.Id;
                dbContext.CertificateAttestations.Add(evidence);
            }

            await SetFieldsAsync(document, fields, cancellationToken);
            if (owned is not null)
            {
                await owned.CommitAsync(cancellationToken);
            }
        }

        // After the commit: an event announcing an enrolment that then rolled back would be a lie.
        await audit.RecordAsync(AuditActions.CertificateEnrolled, "Document", document.Id, document.Name,
            auditDetail, cancellationToken: cancellationToken);
        logger.LogInformation("Enrolled certificate {Thumbprint} as document {DocumentId}", thumbprint, document.Id);
        return (await ListVisibleAsync(cancellationToken)).FirstOrDefault(l => l.DocumentId == document.Id)
            ?? new Listed(document.Id, fields["Label"], thumbprint, fields["Serial"], notAfter, null, false, null);
    }

    /// <summary>The tenant's certificate policy; the unset policy when none was saved.</summary>
    public async Task<CertificatePolicy> CurrentPolicyAsync(CancellationToken cancellationToken) =>
        (await CurrentPolicyWithTagAsync(cancellationToken)).Policy;

    /// <summary>
    /// The policy and its tag: the id of the policy document's current version, or <see cref="Guid.Empty"/> before one
    /// was saved. Each save is a new version, so the tag moves with every change, which is what <c>If-Match</c> compares.
    /// </summary>
    public async Task<(CertificatePolicy Policy, Guid Tag)> CurrentPolicyWithTagAsync(CancellationToken cancellationToken)
    {
        if (await PolicyDocumentAsync(cancellationToken) is not { } document
            || await CurrentVersion.ResolveAsync(dbContext.DocumentVersions, document.Id, document.CurrentVersionId, cancellationToken) is not { } version)
        {
            return (CertificatePolicy.Unset, Guid.Empty);
        }

        // Read here and parsed; the bytes never leave the process (PlaintextDoorRatchetTests' internal readers).
        await using var stream = await storage.GetObjectAsync(version.ObjectKey, cancellationToken);
        using var reader = new StreamReader(stream);
        return (CertificatePolicy.FromJson(await reader.ReadToEndAsync(cancellationToken)), version.Id);
    }

    /// <summary>
    /// Saves the policy as a new version of the tenant's policy document, creating it on first use, provided it is still
    /// the one the caller read (<paramref name="ifMatch"/>, the tag of <see cref="CurrentPolicyWithTagAsync"/>). Returns
    /// the new tag.
    /// </summary>
    public async Task<Guid> SavePolicyAsync(CertificatePolicy policy, Guid ifMatch, CancellationToken cancellationToken)
    {
        if (!await CallerAdministersAsync(cancellationToken))
        {
            throw new CertificatePolicyNotYoursToSetException();
        }

        if (policy.Problems() is { Count: > 0 } problems)
        {
            throw new CertificatePolicyRefusedException(
                $"This policy would not work as written, so it was not saved: {string.Join(" ", problems)}");
        }

        var bytes = Encoding.UTF8.GetBytes(policy.ToJson());
        Document document;
        var owned = dbContext.Database.CurrentTransaction is null ? await dbContext.Database.BeginTransactionAsync(cancellationToken) : null;
        await using (owned)
        {
            // THE LOCK, before the comparison: a second save running beside this one waits here, then reads the tag this
            // one committed and is refused. TOKEN DELIBERATELY NOT MOVED: nothing changes, the statement exists only for
            // the row lock it takes (ManualFiler's idiom).
            await dbContext.Tenants
                .Where(t => t.Id == TenantId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.StandardRepositoryId, t => t.StandardRepositoryId), cancellationToken);
            if ((await CurrentPolicyWithTagAsync(cancellationToken)).Tag != ifMatch)
            {
                throw Errors.Exceptions.Concurrency.EtagMismatchException.ForCertificatePolicy();
            }

            if (await PolicyDocumentAsync(cancellationToken) is { } existing)
            {
                document = existing;
                await AddVersionAsync(document, bytes, ".json", "application/json", access.GetCallerIdentity(), cancellationToken);
            }
            else
            {
                var folder = await ReaderCertificateFolder.FindOrCreateAsync(dbContext, TenantId, access.GetCallerIdentity(), cancellationToken)
                    ?? throw new CertificateFolderNotConfiguredException();
                document = await FileAsync(folder.Id, WellKnownMaskIds.CertificatePolicy, "Certificate policy", bytes, ".json", "application/json",
                    access.GetCallerIdentity(), cancellationToken);
            }

            if (owned is not null)
            {
                await owned.CommitAsync(cancellationToken);
            }
        }

        await audit.RecordAsync(AuditActions.CertificatePolicyChanged, "Document", document.Id, document.Name, cancellationToken: cancellationToken);
        return (await CurrentPolicyWithTagAsync(cancellationToken)).Tag;
    }

    private Task<Document?> PolicyDocumentAsync(CancellationToken cancellationToken) =>
        dbContext.Documents
            .Where(d => dbContext.MaskVersions.Any(v => v.Id == d.MaskVersionId && v.MaskId == WellKnownMaskIds.CertificatePolicy))
            .OrderBy(d => d.Id)
            .FirstOrDefaultAsync(cancellationToken);

    // A certificate enrolled again beside its revoked entry (#2317) would take that entry's name, which its folder refuses
    // (a Pixel's re-enrolment of a 5Ci failed with a 500, 2026-11-11): the new document gets the day, and a number when even
    // that is taken. The label field keeps what was given.
    private async Task<string> FreeNameAsync(Guid folderId, string name, CancellationToken cancellationToken)
    {
        var taken = await dbContext.Documents.Where(d => d.ParentId == folderId && d.Name.StartsWith(name))
            .Select(d => d.Name).ToListAsync(cancellationToken);
        if (!taken.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return name;
        }

        var dated = $"{name}, {DateTimeOffset.UtcNow:yyyy-MM-dd}";
        return Enumerable.Range(1, int.MaxValue).Select(n => n == 1 ? dated : $"{dated} ({n})")
            .First(candidate => !taken.Contains(candidate, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<Document> FileAsync(
        Guid folderId, Guid maskId, string name, byte[] bytes, string extension, string contentType,
        (Guid? UserId, Guid? ServiceAccountId) creator, CancellationToken cancellationToken)
    {
        var (userId, serviceAccountId) = creator;
        var document = new Document
        {
            Id = Guid.NewGuid(),
            TenantId = TenantId,
            ParentId = folderId,
            Name = name,
            MaskVersionId = await dbContext.MaskVersions.Where(v => v.MaskId == maskId && v.IsCurrent).Select(v => v.Id).SingleAsync(cancellationToken),
            CreatedByUserId = userId,
            CreatedByServiceAccountId = userId is null ? serviceAccountId : null,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        dbContext.Documents.Add(document);
        await dbContext.SaveChangesAsync(cancellationToken);
        await AddVersionAsync(document, bytes, extension, contentType, creator, cancellationToken);
        return document;
    }

    private async Task AddVersionAsync(
        Document document, byte[] bytes, string extension, string contentType, (Guid? UserId, Guid? ServiceAccountId) creator,
        CancellationToken cancellationToken)
    {
        var (userId, serviceAccountId) = creator;
        var versionId = Guid.NewGuid();
        var objectKey = ObjectKeyBuilder.Build(document.TenantId, document.CreatedAt, document.StorageFolderId, versionId, extension);

        // Through the seam, so at-rest encryption applies exactly as it does to an upload.
        using (var content = new MemoryStream(bytes, writable: false))
        {
            await storage.PutObjectAsync(objectKey, content, contentType, cancellationToken);
        }

        // PENDING and confirmed by the finalizer, never a hand-written Confirmed row: it hashes the stored bytes, numbers
        // the version and joins our transaction.
        //
        // Exempt from duplicate enforcement (ADR 1118): THIS is the core generating a document — the certificate's own
        // bytes at enrolment, and the same certificate again after a revoke or on another enrolment. Nobody is at a
        // dialog, and refusing the second enrolment would make re-enrolment impossible.
        await finalizer.FileAsync(new DocumentVersion
        {
            Id = versionId,
            TenantId = document.TenantId,
            DocumentId = document.Id,
            Status = DocumentVersionStatus.Pending,
            ObjectKey = objectKey,
            CreatedByUserId = userId,
            CreatedByServiceAccountId = userId is null ? serviceAccountId : null,
            DocumentDate = DateOnly.FromDateTime(DateTime.UtcNow),
            CreatedAt = DateTimeOffset.UtcNow,
        }, cancellationToken, duplicates: DuplicatePolicy.Exempt);

        if (document.CurrentVersionId is not null)
        {
            document.CurrentVersionId = null;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task SetFieldsAsync(Document document, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
    {
        var definitions = await dbContext.FieldDefinitions
            .Where(f => f.MaskVersionId == document.MaskVersionId && values.Keys.Contains(f.Name))
            .Select(f => new { f.Id, f.Name })
            .ToListAsync(cancellationToken);
        foreach (var definition in definitions)
        {
            dbContext.FieldValues.Add(new FieldValue
            {
                Id = Guid.NewGuid(),
                TenantId = document.TenantId,
                DocumentId = document.Id,
                FieldDefinitionId = definition.Id,
                Value = values[definition.Name],
            });
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    // A certificate's validity is a pair of UTC instants, stored with their offset (the Valid from/until DateTime fields).
    private static string Instant(DateTimeOffset moment) =>
        moment.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}
