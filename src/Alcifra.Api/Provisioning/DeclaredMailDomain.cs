using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Alcifra.Domain.Tenants;
using Alcifra.Infrastructure.Persistence;

namespace Alcifra.Api.Provisioning;

/// <summary>
/// Registers a mail domain that the stack's own CONFIGURATION declares — already verified (#667, ADR 0692).
/// </summary>
/// <remarks>
/// <para>
/// Delivery accepts only a verified domain, and the ordinary way to become one is a DNS TXT challenge. A
/// declared domain skips it, and that is not a loophole: the operator writing it into the configuration that
/// also creates this tenant and its administrator has already asserted more than a TXT record proves. It is
/// also the only workable answer for the demo and kiosk stacks, which own no zone to publish into.
/// </para>
/// <para>
/// No token is stored. There was never a challenge to answer, and a token sitting on a verified row would
/// suggest something outstanding — an administrator would go looking for a record to publish.
/// </para>
/// <para>
/// One helper rather than a copy per seeder: the rule (idempotent, normalized, verified-on-arrival) is the
/// same wherever a domain is declared, and the second copy is where it would start to differ.
/// </para>
/// </remarks>
public static class DeclaredMailDomain
{
    /// <summary>Registers <paramref name="domain"/> for the tenant if it is not already registered.</summary>
    /// <param name="receiving">
    /// False declares an identity-only domain (ADR 1015): account addresses live on it, no mail is routed to it, and
    /// another tenant may hold it too.
    /// </param>
    /// <returns>True when a row was added — false when it was already there, or the name is unusable.</returns>
    public static async Task<bool> EnsureAsync(
        AlcifraDbContext dbContext,
        Guid tenantId,
        string? domain,
        DateTimeOffset now,
        ILogger? logger = null,
        CancellationToken cancellationToken = default,
        bool receiving = true,
        bool throwOnReceivingConflict = false)
    {
        var trimmed = (domain ?? string.Empty).Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(trimmed))
        {
            return false; // not configured at all — a stack that does not receive mail simply omits it
        }

        if (!Documents.MailDomainName.IsWellFormed(trimmed))
        {
            // Warning: the operator asked for something and got nothing, and nothing else will ever tell them.
            // Mail then fails much later, as "550 no such recipient", with no thread back to this line.
            logger?.LogWarning(
                "Configured mail domain '{Domain}' is not a domain name and was ignored; no mail will be "
                + "accepted for it. Enter the domain part on its own, for example example.com.", trimmed);
            return false;
        }

        // IgnoreQueryFilters: provisioning runs at startup with no current tenant, so the tenant filter would
        // match nothing and this would re-add the row on every boot.
        var normalized = trimmed.ToUpperInvariant();
        var existing = await dbContext.TenantMailDomains.IgnoreQueryFilters(["TenantFilter"])
            .FirstOrDefaultAsync(d => d.TenantId == tenantId && d.NormalizedDomain == normalized, cancellationToken);
        if (existing is not null)
        {
            // The declaration may have grown since the row was created (ADR 1294: a tenant's own domain is also
            // declared receiving by configuration). Add roles and verification; never take a role away — an
            // administrator's removal of receiving is theirs, and the next boot must not undo it silently.
            var changed = false;
            if (!existing.IsIdentity)
            {
                existing.IsIdentity = true;
                changed = true;
            }

            if (existing.VerifiedAt is null)
            {
                existing.VerifiedAt = now;
                existing.VerificationToken = null;
                changed = true;
            }

            if (receiving && !existing.IsReceiving)
            {
                if (await ReceivingElsewhereAsync(dbContext, normalized, existing.Id, cancellationToken))
                {
                    logger?.LogWarning(
                        "Configured mail domain '{Domain}' is already receiving for a different tenant and was "
                        + "NOT made receiving for {TenantId}; no mail will be accepted for it here.", trimmed, tenantId);
                    if (throwOnReceivingConflict)
                    {
                        throw new Alcifra.Api.Errors.Exceptions.MailRouting.MailDomainAlreadyClaimedException(trimmed);
                    }

                    return false;
                }

                existing.IsReceiving = true;
                changed = true;
            }

            if (!changed)
            {
                return false; // already ours in the declared shape: nothing to do
            }

            await dbContext.SaveChangesAsync(cancellationToken);
            logger?.LogInformation(
                "Configured mail domain {Domain} for tenant {TenantId} brought up to date ({Roles}).",
                trimmed, tenantId, Roles(existing.IsIdentity, existing.IsReceiving));
            return false;
        }

        // A RECEIVING domain is unique across the installation, so that check is global — a domain another tenant
        // already receives for must not be claimed here, and finding out by way of a constraint violation would take
        // the whole startup down. An identity-only domain routes nothing and may sit on several tenants (ADR 1015).
        if (receiving && await ReceivingElsewhereAsync(dbContext, normalized, exceptId: null, cancellationToken))
        {
            // The dangerous silence. The operator declared a domain, another tenant already holds it, and
            // without this the stack starts, looks healthy, and refuses every message for a reason nothing
            // reports (ADR 0626).
            logger?.LogWarning(
                "Configured mail domain '{Domain}' is already registered to a different tenant and was NOT "
                + "claimed for {TenantId}; no mail will be accepted for it here.", trimmed, tenantId);
            if (throwOnReceivingConflict)
            {
                throw new Alcifra.Api.Errors.Exceptions.MailRouting.MailDomainAlreadyClaimedException(trimmed);
            }

            return false;
        }

        dbContext.TenantMailDomains.Add(new TenantMailDomain
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Domain = trimmed,
            CreatedAt = now,
            VerifiedAt = now,
            IsIdentity = true,
            IsReceiving = receiving,
        });

        await dbContext.SaveChangesAsync(cancellationToken);

        // A lifecycle milestone: from here the tenant receives mail (or holds accounts on the domain), without anyone
        // having published anything.
        logger?.LogInformation(
            "Mail domain {Domain} declared by configuration for tenant {TenantId} and marked verified ({Roles}).",
            trimmed, tenantId, receiving ? "identity and receiving" : "identity only");

        return true;
    }

    private static Task<bool> ReceivingElsewhereAsync(
        AlcifraDbContext dbContext, string normalized, Guid? exceptId, CancellationToken cancellationToken) =>
        dbContext.TenantMailDomains.IgnoreQueryFilters(["TenantFilter"])
            .AnyAsync(d => d.NormalizedDomain == normalized && d.IsReceiving && d.Id != exceptId, cancellationToken);

    private static string Roles(bool isIdentity, bool isReceiving) => (isIdentity, isReceiving) switch
    {
        (true, true) => "identity and receiving",
        (true, false) => "identity only",
        _ => "receiving only",
    };
}
