using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Alcifra.Infrastructure.Certificates.Policy;

/// <summary>How a certificate is tied to the user it is enrolled for (#1941, ADR 1017).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CertificateBinding>))]
public enum CertificateBinding
{
    /// <summary>The certificate carries the holder's address or one of their identity aliases (ADR 0971, 1015).</summary>
    Strict,

    /// <summary>
    /// The key belongs to the user it was enrolled for, and to nobody else in the tenant. Without a proof of possession
    /// only an administrator enrols, and their enrolment vouches for the holder.
    /// </summary>
    Possession,
}

/// <summary>
/// How much presence a PHONE's own reader key demands before it works (#2575): the tenant's floor, which a person may
/// raise per device and never lower. Enforced by the platform keystore at KEY GENERATION, so a change means the phone
/// generates a new key and re-enrols — never a silent switch.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<CertificatePhoneKeyAuthentication>))]
public enum CertificatePhoneKeyAuthentication
{
    /// <summary>The device's own unlock is the presence check; the key asks for nothing more.</summary>
    None,

    /// <summary>Every use asks for biometrics or the device credential.</summary>
    EveryUse,

    /// <summary>One prompt opens a validity window (<see cref="CertificatePolicy.PhoneKeyAuthenticationWindowSeconds"/>).</summary>
    Window,
}

/// <summary>Whose answer is the tenant's phone-key regime when an Encryption Module is installed (#2575).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CertificatePhoneKeyAuthenticationSource>))]
public enum CertificatePhoneKeyAuthenticationSource
{
    /// <summary>The certificate policy's own <see cref="CertificatePolicy.PhoneKeyAuthentication"/> answers.</summary>
    Core,

    /// <summary>
    /// The installed module's per-tenant answer is asked (ABI 2.5's <c>PhoneKeyAuthentication</c>); a module that does not
    /// answer yet falls back to the policy's own value, never to a weaker regime.
    /// </summary>
    Module,
}

/// <summary>A generic rule: a pattern one of a certificate's addressable values must match.</summary>
/// <param name="Element">An address <see cref="CertificateElement"/> can resolve.</param>
/// <param name="Pattern">A .NET regular expression. Anchoring is the author's business.</param>
public sealed record CertificateRule(string Element, string Pattern);

/// <summary>
/// What a tenant requires of a certificate before it may be enrolled (Encryption Module ADR 0006).
/// </summary>
/// <remarks>
/// <para>
/// <b>Typed constraints AND a generic list</b>, which is one decision rather than two mechanisms competing.
/// The typed ones exist for the REFUSAL MESSAGE: a named constraint can say which rule failed and what it
/// wanted, which is the difference between a user re-enrolling correctly and a user filing a ticket. A purely
/// generic mechanism can only say "rule 3 did not match". The generic list exists because <i>"any other
/// element"</i> was the requirement as stated, and waiting for a release to express one rule is worse than a
/// rule whose failure message is vaguer.
/// </para>
/// <para>
/// <b>An unconfigured tenant gets the product's defaults, not nothing</b>: Encryption Module ADR 0004's cryptographic
/// checks, the key-strength floor (owner-decided 2026-09-30) and the holder's own address on the certificate
/// (<see cref="SanMustMatchAccount"/>, ADR 0971). What a tenant adds on top is its own.
/// </para>
/// </remarks>
public sealed record CertificatePolicy
{
    // RECORD EQUALITY IS NOT MEANINGFUL ON THIS TYPE, the same way it is not on the ABI's TenantLicense and
    // for the same reason: two of these properties are lists, and a record compares a list by REFERENCE — so
    // a policy parsed back from its own stored form never equals the one it came from. Compare ToJson() when
    // identity matters, which is also what a change-detection check would want.

    /// <summary>The policy of a tenant that has not set one — Encryption Module ADR 0004's checks plus the product's defaults.</summary>
    /// <remarks>
    /// <b>"Unset" no longer means unconstrained</b>, and the distinction is the point: a tenant that has
    /// stated nothing still gets <see cref="DefaultMinimumRsaKeySizeBits"/> and
    /// <see cref="DefaultPermittedCurves"/>, because the alternative was an installation with no key floor
    /// whatsoever. What is unset is the TENANT's additions; the floor is the product's.
    /// </remarks>
    public static readonly CertificatePolicy Unset = new();

    /// <summary>A pattern the issuer's whole distinguished name must match.</summary>
    public string? IssuerDnPattern { get; init; }

    /// <summary>A pattern the subject's common name must match.</summary>
    public string? SubjectCnPattern { get; init; }

    /// <summary>
    /// Whether the certificate's e-mail address must be the holder's — <b>on unless the tenant says otherwise</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The product's default since ADR 0971</b> (owner-decided 2026-10-24). It used to be off, so a certificate whose
    /// address was florian@… could be enrolled for crypt@… — by its holder or by an administrator naming a holder —
    /// and every document addressed to crypt@ was then sealed to a key somebody else holds. Binding a certificate to
    /// its holder by address is what makes "the reader's certificates" mean the reader's.
    /// </para>
    /// <para>
    /// <b>Switching it off is a deliberate opt-out</b>, for an authority whose certificates carry no e-mail address at
    /// all. A tenant that never saved a policy has none stored, so it gets the default; a stored policy that lacks the
    /// field reads as on too (the initialiser runs before the JSON is applied). A policy saved BEFORE the default
    /// changed carries an explicit <c>false</c> — the field was always serialised — and keeps it: changing what a
    /// tenant stored is not this default's business.
    /// </para>
    /// <para>
    /// Applied at enrolment only, never to what is already enrolled (see
    /// <see cref="PolicyEnforcement.RefusalForEnrolled"/>).
    /// </para>
    /// </remarks>
    public bool SanMustMatchAccount { get; init; } = true;

    /// <summary>How a certificate is tied to its holder (ADR 1017). Null in a policy saved before the binding existed,
    /// which said it with <see cref="SanMustMatchAccount"/> alone.</summary>
    public CertificateBinding? Binding { get; init; }

    /// <summary>
    /// The binding in force. Either signal for leaving Strict wins: the binding naming Possession, or the address rule
    /// switched off. An older client writes the whole policy back with one field changed, so it may switch the rule off
    /// while echoing the binding it read.
    /// </summary>
    [JsonIgnore]
    public CertificateBinding EffectiveBinding =>
        Binding == CertificateBinding.Possession || !SanMustMatchAccount ? CertificateBinding.Possession : CertificateBinding.Strict;

    /// <summary>
    /// The smallest acceptable RSA key, in bits — <b>RSA only</b>. Null means the product default.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>RSA only, because one number cannot police both algorithms.</b> A P-256 key measures 256 bits and
    /// an RSA-2048 key measures 2048, and they are comparable in neither direction: 256 is a perfectly
    /// strong elliptic-curve key and a catastrophic RSA one. A single minimum set to 2048 refuses every EC
    /// certificate — including a PIV card's, which is the ordinary case this product serves — and set to 256
    /// permits RSA-256. So the RSA floor is a number and the EC floor is a list of curves
    /// (<see cref="PermittedCurves"/>).
    /// </para>
    /// <para>
    /// <b>Null means <see cref="DefaultMinimumRsaKeySizeBits"/>, not "no floor"</b> (owner-decided
    /// 2026-09-30). The field used to be applied only when a tenant set it, so an installation that never
    /// wrote a policy had no minimum at all — and each recipient of an envelope is an independent door, so
    /// one weak key is a weak door on every document that reader can open, while the AES-256 content
    /// encryption and every other recipient look perfectly healthy. A tenant that genuinely wants a lower
    /// floor states a lower number; absence can no longer mean absence.
    /// </para>
    /// </remarks>
    public int? MinimumKeySizeBits { get; init; }

    /// <summary>
    /// The elliptic curves (and X25519) this tenant accepts, by name or OID — empty means
    /// <see cref="DefaultPermittedCurves"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The EC half of the floor above. Spellings are <b>BouncyCastle's registry names</b> (owner-decided) —
    /// <c>secp256r1</c>, <c>secp384r1</c>, <c>secp521r1</c> — so a tenant naming a curve writes a name that
    /// exists rather than one somebody invented; <c>prime256v1</c> (BouncyCastle's documented alias for
    /// secp256r1) and the NIST <c>P-256</c> form are accepted too, as are raw OIDs, because a certificate
    /// tool may print any of them and refusing a correct curve over its spelling is a refusal nobody can act
    /// on.
    /// </para>
    /// <para>
    /// X25519 — the key-agreement curve a PIV key's firmware 5.7+ generates (#1905, ADR 1120) — is policed by this
    /// same list, spelled <c>x25519</c>, <c>curve25519</c> or its OID <c>1.3.101.110</c>. It is a key type of its
    /// own rather than an alias of a NIST curve, but the question the list answers is the same one: which keys may
    /// receive this tenant's sealed documents.
    /// </para>
    /// <para>
    /// A LIST rather than a minimum size: curves are not ordered by strength in a way a number captures, and
    /// the ones worth refusing are refused for their provenance rather than their size.
    /// </para>
    /// </remarks>
    public IReadOnlyList<string> PermittedCurves { get; init; } = [];

    /// <summary>The RSA floor an installation has when its tenant has stated none.</summary>
    /// <remarks>
    /// 2048 rather than 3072: it is the smallest size still generally accepted, and every PIV card and
    /// software keystore in use issues at least it — a floor that refuses hardware people already hold is a
    /// floor that gets lowered rather than met.
    /// </remarks>
    public const int DefaultMinimumRsaKeySizeBits = 2048;

    /// <summary>The curves an installation accepts when its tenant has named none.</summary>
    /// <remarks>
    /// The three NIST prime curves, which is what PIV issues and what .NET and every card can agree on, and
    /// <c>x25519</c> — the key a PIV key's firmware 5.7+ generates in slot 9D, which CMS addresses through RFC 8418
    /// since #1905 (the service and the messenger client write the recipient; the desktop, the phone and the messenger
    /// open it). X25519 used to be deliberately absent because the delivery leg could not complete it; the owner
    /// admitted it once every writer and opener existed (ADR 1120, owner-decided 2026-12-01).
    /// </remarks>
    public static IReadOnlyList<string> DefaultPermittedCurves { get; } = ["secp256r1", "secp384r1", "secp521r1", "x25519"];

    /// <summary>Extended key usages the certificate must carry, by OID.</summary>
    public IReadOnlyList<string> RequiredExtendedKeyUsages { get; init; } = [];

    /// <summary>
    /// The presence a PHONE's own reader key demands (#2575): the tenant's floor, applied when the key is GENERATED and
    /// never afterwards — a person may raise it per device, nobody may lower it.
    /// </summary>
    public CertificatePhoneKeyAuthentication PhoneKeyAuthentication { get; init; }

    /// <summary>The validity window in seconds when <see cref="PhoneKeyAuthentication"/> is Window; null otherwise.</summary>
    public int? PhoneKeyAuthenticationWindowSeconds { get; init; }

    /// <summary>
    /// Whose answer is the tenant's phone-key regime where an Encryption Module is installed (#2575): this policy's, or
    /// the module's per-tenant answer. Without a module licensing the capability the policy's own answer always stands.
    /// </summary>
    public CertificatePhoneKeyAuthenticationSource PhoneKeyAuthenticationSource { get; init; }

    /// <summary>
    /// Whether a SOFTWARE reader key — one that can be exported from the device, like the iOS workaround (#385) such a
    /// key is until Apple's Secure Enclave regression is fixed — may be enrolled (#385, ADR 1128). Off by default: a
    /// hardware-held key is the product's promise, and admitting an exportable one is the tenant administrator's call.
    /// </summary>
    public bool PhoneKeySoftwareAllowed { get; init; }

    /// <summary>
    /// Whether a certificate chaining to a TRUSTED ISSUER root (rung 2, #2818, ADR 1172) is admitted for this tenant:
    /// issuer trust, never key attestation. Off by default; a pinned issuer root alone does not admit anything while
    /// this is off, and an issuer-trusted certificate NEVER satisfies a policy that demands attested keys.
    /// </summary>
    public bool IssuerTrustedAllowed { get; init; }

    /// <summary>
    /// The trust anchors the certificate's chain must reach, the "only our own CAs" rule: one certificate, or several in
    /// one PEM bundle, any of which suffices (#1941, ADR 1017). An organisation with more than one authority lists them
    /// all here, rather than in a table of its own.
    /// </summary>
    public string? TrustAnchorPem { get; init; }

    /// <summary>The anchors in <see cref="TrustAnchorPem"/>, or null when one of its certificates cannot be read.</summary>
    public static X509Certificate2Collection? Anchors(string pem)
    {
        var blocks = pem.Split("-----BEGIN CERTIFICATE-----").Length - 1;
        try
        {
            var anchors = new X509Certificate2Collection();
            anchors.ImportFromPem(pem);
            return blocks > 0 && anchors.Count == blocks ? anchors : null;
        }
        catch (Exception exception) when (exception is System.Security.Cryptography.CryptographicException
            or ArgumentException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Everything the typed constraints do not cover.</summary>
    public IReadOnlyList<CertificateRule> Rules { get; init; } = [];

    /// <summary>True when this policy states nothing beyond the product's defaults — what a tenant that never saved one has.</summary>
    /// <remarks>
    /// <b>Not "asks for nothing" any more</b>: the defaults include the key-strength floor and, since ADR 0971, the
    /// holder's address. So an unset policy is no reason to skip enforcement, and nothing uses it as one.
    /// </remarks>
    [JsonIgnore]
    public bool IsUnset =>
        IssuerDnPattern is null && SubjectCnPattern is null && EffectiveBinding == CertificateBinding.Strict
        && MinimumKeySizeBits is null && PermittedCurves.Count == 0 && RequiredExtendedKeyUsages.Count == 0
        && TrustAnchorPem is null && Rules.Count == 0
        && PhoneKeyAuthentication == CertificatePhoneKeyAuthentication.None
        && PhoneKeyAuthenticationWindowSeconds is null
        && PhoneKeyAuthenticationSource == CertificatePhoneKeyAuthenticationSource.Core
        && !PhoneKeySoftwareAllowed;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The stored form — a policy is a DOCUMENT (core ADR 0738: a read model holds derived data only).</summary>
    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// Reads a stored policy, treating an unreadable one as UNSET rather than throwing.
    /// </summary>
    /// <remarks>
    /// Deliberate, and the direction matters: this is read on the enrolment path, and a policy document
    /// somebody edited by hand into invalid JSON must not make enrolment impossible — it must make it
    /// unconstrained, which is the behaviour of a tenant that never set one. The surface is what refuses bad
    /// input; this is the last line, and the safe failure here is "no extra requirements" rather than "no
    /// enrolment at all".
    /// <para>
    /// The opposite choice was considered: refusing every enrolment on a corrupt policy is arguably safer for
    /// a tenant that MEANT to constrain. It was rejected because the failure is indistinguishable at the door
    /// from the policy being strict, and an administrator would be debugging a rule they cannot see.
    /// </para>
    /// </remarks>
    public static CertificatePolicy FromJson(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? Unset
            : TryParse(json) ?? Unset;

    private static CertificatePolicy? TryParse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<CertificatePolicy>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// What is wrong with this policy, for the surface to refuse before storing it — empty when it is usable.
    /// </summary>
    /// <remarks>
    /// <b>This is why the policy has a surface of its own rather than a settings text box</b> (Encryption Module ADR 0006): a
    /// rule whose regex does not compile, or whose element nothing resolves, matches NOTHING — and on a
    /// sealed-delivery tenant a policy matching nothing locks every reader out of their own documents, with
    /// saving an admin form as the act that did it. Refused where it is typed, or not at all.
    /// </remarks>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();

        foreach (var (pattern, name) in new[]
        {
            (IssuerDnPattern, nameof(IssuerDnPattern)),
            (SubjectCnPattern, nameof(SubjectCnPattern)),
        })
        {
            if (pattern is { Length: > 0 } && !Compiles(pattern))
            {
                problems.Add($"{name} is not a valid regular expression.");
            }
        }

        if (MinimumKeySizeBits is { } bits and (< 1024 or > 16384))
        {
            // Bounded on BOTH sides on purpose: a floor below 1024 is not a policy, and a ceiling nothing can
            // satisfy is the lock-out this method exists to prevent — a typo of 40960 would refuse every
            // certificate in existence.
            problems.Add($"MinimumKeySizeBits must be between 1024 and 16384; got {bits}.");
        }

        foreach (var oid in RequiredExtendedKeyUsages.Where(o => !LooksLikeOid(o)))
        {
            problems.Add($"RequiredExtendedKeyUsages contains '{oid}', which is not an OID.");
        }

        if (TrustAnchorPem is { Length: > 0 } anchor && Anchors(anchor) is null)
        {
            problems.Add("TrustAnchorPem is not one or more readable certificates.");
        }

        // A window is a POSITIVE number of seconds up to an hour, and it must not ride along with another regime: the
        // two stored together would leave the answer to whichever reader looked first.
        if (PhoneKeyAuthentication == CertificatePhoneKeyAuthentication.Window)
        {
            if (PhoneKeyAuthenticationWindowSeconds is not (>= 1 and <= 3600))
            {
                problems.Add(
                    $"PhoneKeyAuthenticationWindowSeconds must be between 1 and 3600 when the phone-key regime is 'window'; "
                    + $"got {PhoneKeyAuthenticationWindowSeconds?.ToString() ?? "nothing"}.");
            }
        }
        else if (PhoneKeyAuthenticationWindowSeconds is not null)
        {
            problems.Add("PhoneKeyAuthenticationWindowSeconds is only meaningful when the phone-key regime is 'window'.");
        }

        for (var i = 0; i < Rules.Count; i++)
        {
            var rule = Rules[i];
            if (!CertificateElement.IsKnown(rule.Element))
            {
                problems.Add(
                    $"Rule {i + 1} addresses '{rule.Element}', which this module cannot resolve. "
                    + $"Use one of: {CertificateElement.Describe()}.");
            }

            if (!Compiles(rule.Pattern))
            {
                problems.Add($"Rule {i + 1}'s pattern is not a valid regular expression.");
            }
        }

        return problems;
    }

    private static bool Compiles(string pattern)
    {
        try
        {
            // Constructed rather than merely parsed, and with a timeout: a stored pattern is evaluated per
            // certificate per listing, so a catastrophically backtracking one would be a denial of service an
            // administrator could save by accident.
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100));
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool LooksLikeOid(string value) =>
        value.Split('.') is { Length: >= 2 } parts
        && parts.All(part => part.Length > 0 && part.All(char.IsAsciiDigit));
}
