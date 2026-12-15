using Asp.Versioning;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Alcifra.Api.Certificates;
using Alcifra.Api.Errors.Exceptions.Certificates;
using Alcifra.Infrastructure.Certificates.Policy;
using Alcifra.Infrastructure.Modules;

namespace Alcifra.Api.Controllers;

/// <summary>
/// The tenant's certificate policy (ADR 0936, moved from the Encryption Module): what a certificate must meet before it
/// is enrolled. Anyone may read it, because a refused enrollee needs to see what is wanted; only an administrator
/// replaces it, and a policy that cannot work is refused with every problem at once.
/// </summary>
[ApiController]
[ApiVersion("1.0")]
[Route("api/certificate-policy")]
[Authorize]
public class CertificatePolicyController(
    CertificateEnrolment enrolment, ModuleOfflineExportPolicy modulePolicy, ILogger<CertificatePolicyController> logger) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<CertificatePolicyResource>> Get(CancellationToken cancellationToken)
    {
        var (policy, tag) = await enrolment.CurrentPolicyWithTagAsync(cancellationToken);
        Response.Headers.ETag = $"\"{tag}\"";
        return Ok(await ResourceAsync(policy, cancellationToken));
    }

    // Standing convention: every GET action gets a companion HEAD action of its own.
    [HttpHead]
    public async Task<IActionResult> Head(CancellationToken cancellationToken)
    {
        Response.Headers.ETag = $"\"{(await enrolment.CurrentPolicyWithTagAsync(cancellationToken)).Tag}\"";
        return NoContent();
    }

    // The precondition is the tag of the policy the administrator SAW (ADR 0794): 428 without one, 412 when another
    // save came first.
    [HttpPut]
    public async Task<ActionResult<CertificatePolicyResource>> Put(
        [FromBody] CertificatePolicyResource request, CancellationToken cancellationToken)
    {
        // Either signal for leaving Strict wins (CertificatePolicy.EffectiveBinding): an older client switches the address
        // rule off while echoing the binding it read. Both are stored consistently.
        var binding = Binding(request.Binding) == CertificateBinding.Possession || !request.SanMustMatchAccount
            ? CertificateBinding.Possession
            : CertificateBinding.Strict;

        // The phone-key regime (#2575) follows the same compat rule as the binding: a client that cannot state it (one
        // written before the field existed) leaves the tenant's stored answer alone instead of silently weakening it. A
        // client that names the regime states the whole of it, window included.
        var current = await enrolment.CurrentPolicyAsync(cancellationToken);
        var phoneNamed = Trimmed(request.PhoneKeyAuthentication);
        var policy = new CertificatePolicy
        {
            IssuerDnPattern = Trimmed(request.IssuerDnPattern),
            SubjectCnPattern = Trimmed(request.SubjectCnPattern),
            Binding = binding,
            SanMustMatchAccount = binding == CertificateBinding.Strict,
            MinimumKeySizeBits = request.MinimumKeySizeBits,
            PermittedCurves = request.PermittedCurves ?? [],
            RequiredExtendedKeyUsages = [.. (request.RequiredExtendedKeyUsages ?? []).Where(o => o.Length > 0)],
            TrustAnchorPem = Trimmed(request.TrustAnchorPem),
            Rules = [.. (request.Rules ?? []).Select(r => new CertificateRule(r.Element ?? string.Empty, r.Pattern ?? string.Empty))],
            PhoneKeyAuthentication = phoneNamed is null ? current.PhoneKeyAuthentication : ParsedPhoneKeyAuthentication(phoneNamed),
            PhoneKeyAuthenticationWindowSeconds = phoneNamed is null
                ? current.PhoneKeyAuthenticationWindowSeconds
                : request.PhoneKeyAuthenticationWindowSeconds,
            PhoneKeyAuthenticationSource = Trimmed(request.PhoneKeyAuthenticationSource) is { } source
                ? ParsedPhoneKeyAuthenticationSource(source)
                : current.PhoneKeyAuthenticationSource,
            // Off unless stated, and an older client naming nothing keeps the tenant's stored answer — the same rule the
            // regime follows above.
            PhoneKeySoftwareAllowed = request.PhoneKeySoftwareAllowed ?? current.PhoneKeySoftwareAllowed,
            // Rung 2 (#2818, ADR 1172): issuer-trusted certificates admitted by this tenant. Off unless stated.
            IssuerTrustedAllowed = request.IssuerTrustedAllowed ?? current.IssuerTrustedAllowed,
        };
        var tag = await enrolment.SavePolicyAsync(policy, Concurrency.ConcurrencyHeaders.RequireIfMatch(Request), cancellationToken);
        Response.Headers.ETag = $"\"{tag}\"";
        return Ok(await ResourceAsync(policy, cancellationToken));
    }

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static CertificatePhoneKeyAuthentication ParsedPhoneKeyAuthentication(string value) =>
        value.ToLowerInvariant() switch
        {
            "none" => CertificatePhoneKeyAuthentication.None,
            "everyuse" => CertificatePhoneKeyAuthentication.EveryUse,
            "window" => CertificatePhoneKeyAuthentication.Window,
            _ => throw new CertificatePhoneKeyAuthenticationUnknownException(value),
        };

    private static CertificatePhoneKeyAuthenticationSource ParsedPhoneKeyAuthenticationSource(string value) =>
        value.ToLowerInvariant() switch
        {
            "core" => CertificatePhoneKeyAuthenticationSource.Core,
            "module" => CertificatePhoneKeyAuthenticationSource.Module,
            _ => throw new CertificatePhoneKeyAuthenticationSourceUnknownException(value),
        };

    private static string PhoneKeyAuthenticationWire(CertificatePhoneKeyAuthentication regime) => regime switch
    {
        CertificatePhoneKeyAuthentication.EveryUse => "everyUse",
        CertificatePhoneKeyAuthentication.Window => "window",
        _ => "none",
    };

    private static CertificateBinding? Binding(string? value) => Trimmed(value)?.ToLowerInvariant() switch
    {
        null => null,
        "strict" => CertificateBinding.Strict,
        "possession" => CertificateBinding.Possession,
        _ => throw new Errors.Exceptions.Certificates.CertificateBindingUnknownException(value!.Trim()),
    };

    /// <summary>
    /// The policy as the wire shows it, with the phone-key answer AS IT STANDS: where the administrator chose the module
    /// as the home (#2575), the module's per-tenant answer is asked — falling back to the policy's own value when the
    /// module answers nothing, so an installation mid-upgrade never publishes a weaker regime than the tenant stored.
    /// </summary>
    private async Task<CertificatePolicyResource> ResourceAsync(CertificatePolicy policy, CancellationToken cancellationToken)
    {
        var (effective, window) = (policy.PhoneKeyAuthentication, policy.PhoneKeyAuthenticationWindowSeconds);
        if (policy.PhoneKeyAuthenticationSource == CertificatePhoneKeyAuthenticationSource.Module)
        {
            var answer = await modulePolicy.ForTenantAsync(cancellationToken);
            if (answer.PhoneKeyAuthentication is { Length: > 0 } named)
            {
                try
                {
                    effective = ParsedPhoneKeyAuthentication(named);
                    window = effective == CertificatePhoneKeyAuthentication.Window
                        ? answer.PhoneKeyAuthenticationWindowSeconds
                        : null;
                }
                catch (CertificatePhoneKeyAuthenticationUnknownException)
                {
                    // A module answering outside the vocabulary is a defect beside us, not the tenant's: the stored
                    // policy stands, and the warning says who to fix.
                    logger.LogWarning(
                        "The module answered phone-key authentication '{Answer}', which is not none, everyUse or window; the certificate policy's value stands",
                        named);
                }
            }
        }

        return new CertificatePolicyResource
        {
            IssuerDnPattern = policy.IssuerDnPattern,
            SubjectCnPattern = policy.SubjectCnPattern,
            Binding = policy.EffectiveBinding.ToString().ToLowerInvariant(),
            SanMustMatchAccount = policy.EffectiveBinding == CertificateBinding.Strict,
            MinimumKeySizeBits = policy.MinimumKeySizeBits,
            PermittedCurves = [.. policy.PermittedCurves],
            DefaultMinimumRsaKeySizeBits = CertificatePolicy.DefaultMinimumRsaKeySizeBits,
            DefaultPermittedCurves = [.. CertificatePolicy.DefaultPermittedCurves],
            RequiredExtendedKeyUsages = [.. policy.RequiredExtendedKeyUsages],
            TrustAnchorPem = policy.TrustAnchorPem,
            Rules = [.. policy.Rules.Select(r => new CertificateRuleResource { Element = r.Element, Pattern = r.Pattern })],
            PhoneKeyAuthentication = PhoneKeyAuthenticationWire(policy.PhoneKeyAuthentication),
            PhoneKeyAuthenticationWindowSeconds = policy.PhoneKeyAuthenticationWindowSeconds,
            PhoneKeyAuthenticationSource = policy.PhoneKeyAuthenticationSource == CertificatePhoneKeyAuthenticationSource.Module ? "module" : "core",
            EffectivePhoneKeyAuthentication = PhoneKeyAuthenticationWire(effective),
            EffectivePhoneKeyAuthenticationWindowSeconds = window,
            PhoneKeySoftwareAllowed = policy.PhoneKeySoftwareAllowed,
            IssuerTrustedAllowed = policy.IssuerTrustedAllowed,
            // Served WITH the policy, so the form that edits a rule already holds what a rule may address (ADR 0557).
            AddressableElements = CertificateElement.Describe(),
        };
    }

    public class CertificatePolicyResource
    {
        public string? IssuerDnPattern { get; set; }
        public string? SubjectCnPattern { get; set; }
        // On unless the request says otherwise (ADR 0971): a replacement that leaves the field out keeps the product's
        // default instead of silently opting the tenant out of it.
        public bool SanMustMatchAccount { get; set; } = true;

        /// <summary><c>strict</c> or <c>possession</c> (ADR 1017). Left out, the address rule above decides, as before.</summary>
        public string? Binding { get; set; }
        public int? MinimumKeySizeBits { get; set; }
        public List<string>? PermittedCurves { get; set; }
        public int DefaultMinimumRsaKeySizeBits { get; set; }
        public List<string>? DefaultPermittedCurves { get; set; }
        public List<string>? RequiredExtendedKeyUsages { get; set; }
        public string? TrustAnchorPem { get; set; }
        public List<CertificateRuleResource>? Rules { get; set; }
        public string? AddressableElements { get; set; }

        /// <summary><c>none</c>, <c>everyUse</c> or <c>window</c> (#2575). Left out, the tenant's stored regime stands.</summary>
        public string? PhoneKeyAuthentication { get; set; }

        /// <summary>The validity window in seconds, when the regime is <c>window</c>.</summary>
        public int? PhoneKeyAuthenticationWindowSeconds { get; set; }

        /// <summary><c>core</c> or <c>module</c>: whose answer is the tenant's regime where a module is installed.</summary>
        public string? PhoneKeyAuthenticationSource { get; set; }

        /// <summary>What phones must apply now: the module's answer where it is the chosen home, else the stored one.</summary>
        public string? EffectivePhoneKeyAuthentication { get; set; }

        /// <summary>The effective regime's window, when it is <c>window</c>.</summary>
        public int? EffectivePhoneKeyAuthenticationWindowSeconds { get; set; }

        /// <summary>Whether SOFTWARE reader keys may be enrolled (#385, ADR 1128). Left out, the stored answer stands.</summary>
        public bool? PhoneKeySoftwareAllowed { get; set; }

        /// <summary>Whether issuer-trusted certificates are admitted (#2818, ADR 1172). Left out, the stored answer stands.</summary>
        public bool? IssuerTrustedAllowed { get; set; }
    }

    public class CertificateRuleResource
    {
        public string? Element { get; set; }
        public string? Pattern { get; set; }
    }
}
