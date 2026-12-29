using Alcifra.ApiClient;
using Alcifra.Cli.Infrastructure;
using Alcifra.HardwareKeys;

namespace Alcifra.Cli.Commands;

/// <summary>One usable certificate on a hardware token, with its purpose and attestation.</summary>
internal sealed record TokenEnrolmentCertificate(
    CardCertificates.Found Found,
    CardCertificateUse Use,
    EnrolledCertificatesClient.KeyAttestation? Attestation)
{
    public bool IsOfflineSigning => Use == CardCertificateUse.OfflineSigning;
}

/// <summary>A token's enrolable certificates, one reader and/or one offline-signing key.</summary>
internal sealed record TokenEnrolmentCandidates(
    string Serial,
    string Label,
    IReadOnlyList<TokenEnrolmentCertificate> Certificates)
{
    public string Display => Label.Length > 0 ? $"{Label} ({Serial})" : Serial;

    public IReadOnlyList<TokenEnrolmentCertificate> Readers =>
        [.. Certificates.Where(one => one.Use == CardCertificateUse.Reader)];

    public IReadOnlyList<TokenEnrolmentCertificate> Signers =>
        [.. Certificates.Where(one => one.Use == CardCertificateUse.OfflineSigning)];
}

/// <summary>
/// Token-aware enrolment planning (the CLI's sibling of the desktop's inline token list): reads the certificates
/// the configured PKCS#11 modules find, groups them by token, classifies each by key usage, and turns a chosen
/// token into the plans one <c>alcifra certificates enrol --from-card</c> sends.
/// </summary>
internal static class CertificateTokenEnrolment
{
    /// <summary>Tokens carrying at least one certificate the product can enrol (reader or offline signing).</summary>
    public static IReadOnlyList<TokenEnrolmentCandidates> Discover(IReadOnlyList<CardCertificates.Found> all) =>
        [.. CardCertificates.Choices(all)
            .Select(found => (found, use: CardCertificateUses.UseOf(found.Certificate)))
            .Where(candidate => candidate.use != CardCertificateUse.None)
            .GroupBy(candidate => (candidate.found.TokenSerial, candidate.found.TokenLabel))
            .Select(group => new TokenEnrolmentCandidates(
                group.Key.TokenSerial,
                group.Key.TokenLabel,
                [.. group.Select(candidate => new TokenEnrolmentCertificate(
                    candidate.found,
                    candidate.use,
                    CardCertificates.EvidenceFor(all, candidate.found)))]))
            .OrderBy(token => token.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(token => token.Serial, StringComparer.Ordinal)];

    /// <summary>The one token to enrol: the selected one, or the only token present.</summary>
    public static TokenEnrolmentCandidates Select(IReadOnlyList<TokenEnrolmentCandidates> tokens, string? selector)
    {
        if (tokens.Count == 0)
        {
            throw new CliException(
                "No configured card or token carries a certificate that can be enrolled "
                + "(a reader key with keyAgreement or keyEncipherment, or a DigitalSignature-only signing key).");
        }

        if (selector is { Length: > 0 })
        {
            var wanted = selector.Trim();
            var bySerial = tokens.Where(t => string.Equals(t.Serial, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            var matches = bySerial.Count > 0
                ? bySerial
                : [.. tokens.Where(t => string.Equals(t.Label, wanted, StringComparison.OrdinalIgnoreCase))];
            return matches.Count switch
            {
                1 => matches[0],
                0 => throw new CliException($"No token matches '{wanted}'. Present: {string.Join("; ", tokens.Select(t => t.Display))}."),
                _ => throw new CliException($"'{wanted}' names more than one token; name it by serial: {string.Join("; ", matches.Select(t => t.Display))}."),
            };
        }

        return tokens.Count == 1
            ? tokens[0]
            : throw new CliException(
                $"More than one token carries certificates to enrol: {string.Join("; ", tokens.Select(t => t.Display))}. "
                + "Name one with --token <serial-or-label>.");
    }

    /// <summary>
    /// The certificates one invocation enrols: the token's reader and signing certificate, in that order. A token
    /// carrying several certificates of the same use is refused rather than guessed — the operator can name the file.
    /// </summary>
    public static IReadOnlyList<TokenEnrolmentCertificate> Plan(TokenEnrolmentCandidates token)
    {
        RequireAtMostOne(token, token.Readers, "reader");
        RequireAtMostOne(token, token.Signers, "offline-signing");
        return
        [
            .. token.Readers,
            .. token.Signers,
        ];
    }

    /// <summary>
    /// The label each certificate in the plan is enrolled under: the chosen base (or the token's own name) with the
    /// purpose in parentheses, so a reader and a signing key on one token are distinguishable in the list.
    /// </summary>
    public static string LabelFor(TokenEnrolmentCandidates token, TokenEnrolmentCertificate certificate, string? baseLabel)
    {
        var root = baseLabel is { Length: > 0 } chosen && !string.IsNullOrWhiteSpace(chosen)
            ? chosen.Trim()
            : token.Label.Length > 0 ? token.Label : token.Serial;
        return $"{root} ({(certificate.IsOfflineSigning ? "offline signing" : "reader")})";
    }

    private static void RequireAtMostOne(
        TokenEnrolmentCandidates token, IReadOnlyList<TokenEnrolmentCertificate> candidates, string purpose)
    {
        if (candidates.Count > 1)
        {
            throw new CliException(
                $"The token '{token.Display}' carries {candidates.Count} {purpose} certificates "
                + $"({string.Join(", ", candidates.Select(c => c.Found.ObjectLabel))}); enrol each one with --file instead.");
        }
    }
}
