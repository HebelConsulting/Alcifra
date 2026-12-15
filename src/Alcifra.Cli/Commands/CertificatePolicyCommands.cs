using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Alcifra.Cli.Infrastructure;
using Spectre.Console.Cli;

namespace Alcifra.Cli.Commands;

/// <summary>
/// Shows the tenant's certificate policy (ADR 0936): what a certificate must meet before it is enrolled.
/// </summary>
/// <remarks>
/// Followed from the root's <c>certificatePolicy</c> rel, present while a module licensing enrolment is active. Anyone
/// may read it, because a refused enrollee needs to see what is wanted.
/// </remarks>
public sealed class CertificatePolicyShowCommand(ILogger<CertificatePolicyShowCommand> logger) : AsyncCommand<TenantSessionSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, TenantSessionSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var (_, resource, _) = await CertificatePolicySurface.ReadAsync(new AlcifraApi(http), cancellationToken);
        CertificatePolicySurface.Report(logger, resource);
        return 0;
    }
}

public sealed class CertificatePolicySetSettings : TenantSessionSettings
{
    [CommandOption("--binding <strict|possession>")]
    [Description("How a certificate is tied to its holder (ADR 1017). strict (the default): it carries the holder's address or one of their identity aliases. possession: an administrator enrols the key for its holder, who cannot enrol one themselves until they can prove holding it.")]
    public string? Binding { get; init; }

    [CommandOption("--san-must-match-account <on|off>")]
    [Description("The earlier spelling of --binding: on is strict, off is possession.")]
    public string? SanMustMatchAccount { get; init; }

    // The binding asked for, from either spelling; null when none was named or it was misspelt.
    public string? Chosen => (Binding?.ToLowerInvariant(), SanMustMatchAccount) switch
    {
        ("strict" or "possession", null) => Binding!.ToLowerInvariant(),
        (null, "on") => "strict",
        (null, "off") => "possession",
        _ => null,
    };

    [CommandOption("--trust-anchors <file|none>")]
    [Description("The certificate authorities a certificate must chain to: a PEM file with one certificate or several, any of which suffices (ADR 1017). none removes the rule.")]
    public string? TrustAnchors { get; init; }

    [CommandOption("--phone-key <none|everyuse|window>")]
    [Description("The presence a phone's own reader key must demand (#2575), the tenant's floor: none (the device's unlock is the presence check), everyuse (a prompt before every use), window (one prompt opens a validity window).")]
    public string? PhoneKey { get; init; }

    [CommandOption("--phone-key-window <seconds>")]
    [Description("The validity window in seconds (1–3600) when --phone-key window.")]
    public int? PhoneKeyWindow { get; init; }

    [CommandOption("--phone-key-source <core|module>")]
    [Description("Whose answer is the tenant's phone-key regime where an Encryption Module is installed: core (this policy) or module (the module's per-tenant answer). Without a module the policy's own answer stands.")]
    public string? PhoneKeySource { get; init; }

    [CommandOption("--phone-key-software <allowed|refused>")]
    [Description("Whether a SOFTWARE reader key may be enrolled (#385, ADR 1128): a key that can be exported from the device, the iOS workaround until Apple's Secure Enclave regression is fixed. Refused by default.")]
    public string? PhoneKeySoftware { get; init; }

    [CommandOption("--issuer-trusted <allowed|refused>")]
    [Description("Whether a certificate whose chain reaches an issuer root the platform administrator pinned is admitted as ISSUER-TRUSTED (rung 2, ADR 1172) — never attested. Refused by default.")]
    public string? IssuerTrusted { get; init; }

    public override Spectre.Console.ValidationResult Validate() => (Binding, SanMustMatchAccount, TrustAnchors, PhoneKey, PhoneKeyWindow, PhoneKeySource, PhoneKeySoftware, IssuerTrusted) switch
    {
        (null, null, null, null, null, null, null, null) =>
            Spectre.Console.ValidationResult.Error(
                "Name what to change: --binding strict|possession, --trust-anchors <file>|none, --phone-key none|everyuse|window, --phone-key-source core|module, --phone-key-software allowed|refused, --issuer-trusted allowed|refused."),
        ({ }, { }, _, _, _, _, _, _) => Spectre.Console.ValidationResult.Error("Name the binding once: --binding, or its earlier spelling --san-must-match-account."),
        _ when (Binding is not null || SanMustMatchAccount is not null) && Chosen is null =>
            Spectre.Console.ValidationResult.Error("--binding takes strict or possession; --san-must-match-account takes on or off."),
        (_, _, { } file, _, _, _, _, _) when file != "none" && !File.Exists(file) =>
            Spectre.Console.ValidationResult.Error($"No file '{file}' to read the trust anchors from."),
        _ when PhoneKey is { } key && key.ToLowerInvariant() is not ("none" or "everyuse" or "window") =>
            Spectre.Console.ValidationResult.Error("--phone-key takes none, everyuse or window."),
        _ when PhoneKeySource is { } source && source.ToLowerInvariant() is not ("core" or "module") =>
            Spectre.Console.ValidationResult.Error("--phone-key-source takes core or module."),
        _ when PhoneKeySoftware is { } software && software.ToLowerInvariant() is not ("allowed" or "refused") =>
            Spectre.Console.ValidationResult.Error("--phone-key-software takes allowed or refused."),
        _ when IssuerTrusted is { } issuer && issuer.ToLowerInvariant() is not ("allowed" or "refused") =>
            Spectre.Console.ValidationResult.Error("--issuer-trusted takes allowed or refused."),
        _ when PhoneKeyWindow is not null && PhoneKey?.ToLowerInvariant() != "window" =>
            Spectre.Console.ValidationResult.Error("--phone-key-window belongs with --phone-key window."),
        _ when PhoneKey?.ToLowerInvariant() == "window" && PhoneKeyWindow is not (>= 1 and <= 3600) =>
            Spectre.Console.ValidationResult.Error("--phone-key window needs --phone-key-window <seconds> between 1 and 3600."),
        _ => base.Validate(),
    };

    // The anchors to set: the file's PEM, an empty string for none, or null when not named.
    public string? AnchorsPem => TrustAnchors switch
    {
        null => null,
        "none" => string.Empty,
        var file => File.ReadAllText(file),
    };
}

/// <summary>
/// Changes the tenant's certificate policy (ADR 0971). What is not named keeps its current value.
/// </summary>
/// <remarks>
/// Reads the policy for its ETag and writes the WHOLE policy back with that ETag as <c>If-Match</c> — every rule the
/// administrator did not name travels unchanged, and a colleague's change in between is refused rather than overwritten.
/// The rule takes effect at the next enrolment; nothing already enrolled is re-checked.
/// </remarks>
public sealed class CertificatePolicySetCommand(ILogger<CertificatePolicySetCommand> logger) : AsyncCommand<CertificatePolicySetSettings>
{
    protected override async Task<int> ExecuteAsync(
        CommandContext context, CertificatePolicySetSettings settings, CancellationToken cancellationToken)
    {
        using var http = TenantHttp.Client(settings);
        var written = await CertificatePolicySurface.SetAsync(
            new AlcifraApi(http), settings.Chosen, settings.AnchorsPem,
            settings.PhoneKey, settings.PhoneKeyWindow, settings.PhoneKeySource, settings.PhoneKeySoftware, settings.IssuerTrusted, cancellationToken);
        CertificatePolicySurface.Report(logger, written);
        return 0;
    }
}

public static class CertificatePolicySurface
{
    public const string Rel = "certificatePolicy";

    public const string LegacyRel = "encryption:certificate-policy";

    /// <summary>The policy's address, the policy, and its ETag.</summary>
    public static async Task<(string Href, JsonElement Resource, string? ETag)> ReadAsync(AlcifraApi api, CancellationToken cancellationToken)
    {
        var href = await AddressAsync(new Hypermedia(api), cancellationToken);
        var (resource, etag) = await api.GetWithETagAsync(href, cancellationToken);
        return (href, resource, etag);
    }

    /// <summary>Sets the binding (<c>strict</c> or <c>possession</c>), keeping every other rule as read; returns the policy
    /// as written. Both fields are written, so a server that knows only the address rule reads the same choice.</summary>
    public static Task<JsonElement> SetBindingAsync(AlcifraApi api, string binding, CancellationToken cancellationToken) =>
        SetAsync(api, binding, anchorsPem: null, phoneKey: null, phoneKeyWindow: null, phoneKeySource: null, phoneKeySoftware: null, issuerTrusted: null, cancellationToken);

    /// <summary>
    /// Sets what was named, keeping every other rule as read, in ONE write under the tag of the read: the binding, the
    /// trust anchors (a PEM with one certificate or several; empty removes them), and the phone-key regime with its
    /// window and its home (#2575). Returns the policy as written.
    /// </summary>
    public static async Task<JsonElement> SetAsync(
        AlcifraApi api, string? binding, string? anchorsPem, string? phoneKey, int? phoneKeyWindow, string? phoneKeySource,
        string? phoneKeySoftware, string? issuerTrusted, CancellationToken cancellationToken)
    {
        var (href, resource, etag) = await ReadAsync(api, cancellationToken);
        var policy = JsonNode.Parse(resource.GetRawText())?.AsObject()
            ?? throw new CliException("The certificate policy could not be read back.");
        if (binding is not null)
        {
            policy["binding"] = binding;
            policy["sanMustMatchAccount"] = binding == "strict";
        }

        if (anchorsPem is not null)
        {
            policy["trustAnchorPem"] = anchorsPem.Length == 0 ? null : anchorsPem;
        }

        if (phoneKey is not null)
        {
            // The whole regime is written when it is named: a window never rides along with another regime.
            var regime = phoneKey.ToLowerInvariant();
            policy["phoneKeyAuthentication"] = regime;
            policy["phoneKeyAuthenticationWindowSeconds"] = regime == "window" ? phoneKeyWindow : null;
        }

        if (phoneKeySource is not null)
        {
            policy["phoneKeyAuthenticationSource"] = phoneKeySource.ToLowerInvariant();
        }

        if (phoneKeySoftware is not null)
        {
            policy["phoneKeySoftwareAllowed"] = phoneKeySoftware.Equals("allowed", StringComparison.OrdinalIgnoreCase);
        }

        if (issuerTrusted is not null)
        {
            policy["issuerTrustedAllowed"] = issuerTrusted.Equals("allowed", StringComparison.OrdinalIgnoreCase);
        }

        return await api.PutWithETagAsync(href, policy, etag, cancellationToken);
    }

    public static void Report(ILogger logger, JsonElement policy)
    {
        logger.LogInformation(
            "Binding: {Binding}. Issuer pattern: {Issuer}. Common-name pattern: {CommonName}. "
            + "RSA minimum: {RsaMinimum} bits. Curves: {Curves}. Required extended key usages: {Ekus}. Own trust anchors: {Anchor}. "
            + "Further rules: {Rules}. Phone key: {PhoneKey}, answered by {PhoneKeySource}. Software keys: {Software}. "
            + "Issuer-trusted certificates: {IssuerTrusted}.",
            Text(policy, "binding") ?? (Flag(policy, "sanMustMatchAccount") ? "strict" : "possession"),
            Text(policy, "issuerDnPattern") ?? "any",
            Text(policy, "subjectCnPattern") ?? "any",
            policy.TryGetProperty("minimumKeySizeBits", out var bits) && bits.ValueKind == JsonValueKind.Number
                ? bits.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)
                : $"{Number(policy, "defaultMinimumRsaKeySizeBits")} (default)",
            List(policy, "permittedCurves") is { Length: > 0 } curves ? curves : $"{List(policy, "defaultPermittedCurves")} (default)",
            List(policy, "requiredExtendedKeyUsages") is { Length: > 0 } ekus ? ekus : "none",
            Text(policy, "trustAnchorPem") is { } anchors
                ? $"{anchors.Split("-----BEGIN CERTIFICATE-----").Length - 1} certificate(s)"
                : "none",
            policy.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array ? rules.GetArrayLength() : 0,
            PhoneKeyText(policy),
            Text(policy, "phoneKeyAuthenticationSource") is "module"
                ? "module (falls back to the policy when the module answers nothing)"
                : "the certificate policy",
            Flag(policy, "phoneKeySoftwareAllowed") ? "allowed (an exportable key may be enrolled)" : "refused (hardware keys only)",
            Flag(policy, "issuerTrustedAllowed") ? "allowed (a chain to a trusted issuer root addresses its holder, never as attested)" : "refused");
    }

    // The EFFECTIVE answer — what phones apply — with its window when it has one; the stored answer is not the story
    // where the module is the chosen home (#2575).
    private static string PhoneKeyText(JsonElement policy) =>
        (Text(policy, "effectivePhoneKeyAuthentication") ?? Text(policy, "phoneKeyAuthentication")) switch
        {
            "everyUse" => "a prompt before every use",
            "window" => "one prompt, then a window"
                + (policy.TryGetProperty("effectivePhoneKeyAuthenticationWindowSeconds", out var seconds) && seconds.ValueKind == JsonValueKind.Number
                    ? $" of {seconds.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)} s"
                    : string.Empty),
            _ => "no prompt (the device's unlock is the presence check)",
        };

    // The core's rel since enrolment moved into the core (ADR 0936); the Encryption Module's name is followed when an
    // installation still advertises only that, as CertificateSurface does.
    private static async Task<string> AddressAsync(Hypermedia hypermedia, CancellationToken cancellationToken)
    {
        foreach (var rel in new[] { Rel, LegacyRel })
        {
            try
            {
                return await hypermedia.RootHrefAsync(rel, cancellationToken);
            }
            catch (CliException)
            {
                // not advertised under this name; try the next
            }
        }

        throw new CliException(
            "This installation does not offer certificate enrolment for this tenant: no active module licenses it.");
    }

    private static bool Flag(JsonElement resource, string name) =>
        resource.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string? Text(JsonElement resource, string name) =>
        resource.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text
            ? text
            : null;

    private static string Number(JsonElement resource, string name) =>
        resource.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "?";

    private static string List(JsonElement resource, string name) =>
        resource.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? string.Join(", ", value.EnumerateArray().Select(v => v.GetString()))
            : string.Empty;
}
