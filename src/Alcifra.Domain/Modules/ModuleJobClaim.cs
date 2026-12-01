using Alcifra.Domain.Abstractions;

namespace Alcifra.Domain.Modules;

/// <summary>
/// One claimed item of a module background job (ABI 2.4, ADR 1117): the row that makes "both instances run
/// the job" safe. The claim is a row keyed by (tenant, module, job, item) with a lease: a lease EXPIRED or
/// absent is taken by one compare-and-swap, and every other instance's attempt answers "someone else has
/// it" without touching anything.
/// </summary>
/// <remarks>
/// <para>
/// The item key is opaque to the core — the module's own row id or a composed key — so this table carries
/// no module data and nothing to rebuild: it is coordination state between host instances, not a read
/// model. Expired rows are purged by the job worker; a claim that is never released expires by its lease
/// alone, which is what makes a crashed instance cost a retry rather than a stuck item.
/// </para>
/// <para>
/// The claim is an <see cref="IConcurrencyTracked"/> row, and that token IS the compare-and-swap: taking an
/// expired lease loads the row and saves with the token it read, so a racing taker's save loses with
/// <c>DbUpdateConcurrencyException</c> — which is a normal answer here (someone else has it), not an error.
/// The unique key decides the other race, two instances INSERTing the very first claim.
/// </para>
/// </remarks>
public class ModuleJobClaim : ITenantScoped, IConcurrencyTracked
{
    public Guid Id { get; set; }

    public Guid TenantId { get; set; }

    /// <summary>The module's stable identity (<c>IIndustryModule.ModuleId</c>).</summary>
    public string ModuleId { get; set; } = string.Empty;

    /// <summary>The job's stable key within the module (<c>ModuleAbi.ModuleJob.Key</c>) — the ABI type
    /// lives in another assembly, which Domain does not reference.</summary>
    public string JobKey { get; set; } = string.Empty;

    /// <summary>The module's own key for the item — opaque to the core, stable across runs.</summary>
    public string ItemKey { get; set; } = string.Empty;

    /// <summary>When the winning claim took the item.</summary>
    public DateTimeOffset ClaimedAt { get; set; }

    /// <summary>When the claim lapses if it is never released — twice the job's timeout, and at least ten
    /// minutes, so an instance that dies mid-item frees it by expiry.</summary>
    public DateTimeOffset ClaimedUntil { get; set; }

    public Guid ConcurrencyToken { get; set; }
}
