using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Opens a password entry with the reader's HARDWARE key (ADR 0968): the card, through the same PKCS#11 session a sealed
/// document and the Messenger use, PIN asked once per card session. Deliberately NOT the funnel's opener chain, whose
/// first link is the certificate store: a password store's entries are sealed only to ATTESTED hardware certificates
/// (ADR 0963), and a path that tries a software key first is a path that would read one the day a software identity
/// matched. So this opener has no software link, and adding one is a policy change, not a convenience.
/// </summary>
/// <remarks>
/// A cancelled PIN prompt is an <see cref="OperationCanceledException"/>, which the shared wording says by nothing (the
/// user chose it); every other decline is <see cref="EnvelopeNotOpenedException"/> naming what is missing (no reader, no
/// card, not addressed to it). The card session remembers a declined prompt, so a re-seal asks once and an entry this key
/// cannot open is reported rather than asked about again.
/// </remarks>
internal sealed class PasswordKeyOpener(bool selfAddressed) : IEnvelopeOpener
{
    public static readonly PasswordKeyOpener Instance = new(selfAddressed: false);

    /// <summary>
    /// The opener a SESSION signs with: the singleton for a live one, and — for an archive opened with no session at all —
    /// one where the envelope's own recipients are the audience (ADR 0961). A password entry in an offline archive is
    /// sealed to its store's audience; nobody can ask the server which keys are "the user's" there, and the archive
    /// itself names who may read it. Without this the Passwords tab of an opened archive refused every entry with
    /// "Your enrolled keys could not be checked" (owner's walk, 2026-12-03).
    /// </summary>
    public static PasswordKeyOpener ForSession(bool isArchive) => isArchive ? new(selfAddressed: true) : Instance;

    /// <summary>The openers tried, in order: the card alone. Replaced in tests by a key held in memory.</summary>
    internal static IReadOnlyList<EnvelopeOpener.Opener> Openers { get; set; } = [CardEnvelopeOpener.TryOpenNamed];

    /// <summary>The certificates of the keys at hand — the cards the last read saw; replaced in tests.</summary>
    internal static Func<IReadOnlyList<System.Security.Cryptography.X509Certificates.X509Certificate2>> Present { get; set; } = () => CardEnvelopeOpener.LastSeen;

    /// <summary>Whether the user's last PIN prompt was cancelled; replaced in tests with the card's.</summary>
    internal static Func<bool> Declined { get; set; } = () => CardSession.HasDeclined;

    /// <summary>The user asked to open an entry: a PIN prompt they cancelled before is asked again.</summary>
    public static void UserAsked() => CardModule.ForgetDeclines();

    public async Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType)
    {
        var enveloped = SmimeEnvelope.Unwrap(envelope);
        var recipients = EnvelopeRecipients.Of(enveloped);

        // Only a key enrolled for the signed-in user (ADR 0969), as for a sealed document and the Messenger — except in an
        // archive, which has no session to ask: there the envelope's recipient list is the audience the installation wrote.
        var enrolled = selfAddressed
            ? EnvelopeOpener.SelfAddressed(recipients)
            : await EnvelopeOpener.SignedIn(CancellationToken.None);
        if (enrolled.Keys is null)
        {
            throw new EnvelopeStaysSealedException("the keys enrolled for you could not be checked", SealedOutcome.Unknown);
        }

        bool Admitted(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) => SealedContent.Admits(certificate, enrolled);
        foreach (var opener in Openers)
        {
            if (await opener(enveloped, recipients, Admitted) is { } opened)
            {
                return (opened.Bytes, opened.ContentType);
            }
        }

        var outcome = SealedContent.Judge(recipients, Present(), enrolled);
        if (outcome.State == SealedContentState.Sealed && Declined())
        {
            throw new KeyPromptCancelledException(outcome);
        }

        throw new EnvelopeStaysSealedException(CardEnvelopeOpener.WhatIsMissing(), outcome);
    }
}
