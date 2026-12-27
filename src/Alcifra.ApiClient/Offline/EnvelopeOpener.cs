using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using MimeKit;
using MimeKit.Cryptography;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;

namespace Alcifra.ApiClient.Offline;

/// <summary>
/// Opens the CMS envelope a strict-tier read arrives in, using a key this machine can reach (#1353, ADR 0830).
/// Shared by every host (ADR 0917, ADR 1246): the card opener and prompt are host-supplied seams because the
/// shared client library may not reference the PKCS#11 package the desktop and CLI load.
/// </summary>
/// <remarks>
/// <para>
/// A strict tenant never serves readable content: <c>download</c> and <c>preview</c> return
/// <c>application/pkcs7-mime</c> addressed to the reader's registered certificate. Everything this client does
/// with a document — render it, open it in its real application, drag it to the desktop, rasterise its
/// thumbnails — starts from those same bytes, so opening the envelope belongs at the ONE content funnel they
/// all pass through rather than at each of them.
/// </para>
/// <para>
/// <b>An ordinary read is untouched.</b> Anything that is not a pkcs7-mime payload is returned exactly as it
/// arrived, so a non-strict tenant pays nothing and this cannot half-apply.
/// </para>
/// <para>
/// <b>Openers are tried IN ORDER, and the order is the design</b> (ADR 0832). Software first: it costs a
/// certificate-store read, needs no PIN and no hardware, and it is the case a machine with an installed
/// identity is in. The card second, because reaching it means a PIN prompt — asking for one before trying the
/// free thing would make every read on an ordinary machine demand hardware it does not need.
/// </para>
/// <para>
/// Each opener answers <c>null</c> to DECLINE — "this envelope is not addressed to anything I hold" — and
/// throws only when it recognises the envelope as its own and still cannot open it. That distinction is what
/// lets the list fall through cleanly while a real failure still reaches the user with its reason.
/// </para>
/// </remarks>
public static partial class EnvelopeOpener
{
    /// <summary>One way of opening an envelope: the document and its type, or null to decline.</summary>
    /// <param name="enveloped">The CMS envelope as it arrived.</param>
    /// <param name="recipients">
    /// Who it is addressed to, read ONCE by the funnel from public data. Every opener needs this before it
    /// reaches for a key, so it is computed in one place rather than re-derived per opener.
    /// </param>
    /// <remarks>
    /// ASYNCHRONOUS because of exactly one opener: the card may have to ask for a PIN, and a PIN prompt is a
    /// modal dialog. This runs on the UI thread (the funnel's await resumes there), so blocking on
    /// <c>ShowDialog</c> would deadlock the very thread that has to draw it. The software opener does no I/O
    /// and simply completes.
    /// </remarks>
    /// <param name="admitted">
    /// Whether a key may be used at all: its certificate is enrolled for the signed-in user (ADR 0969). Asked before the
    /// key is touched, so a token of somebody else's in the reader is never asked for a PIN.
    /// </param>
    public delegate Task<(byte[] Bytes, string ContentType, string? FileName)?> Opener(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted);

    /// <summary>Where the software private keys come from. Replaced in tests.</summary>
    public static Func<X509Certificate2Collection> Keys { get; set; } = FromUserStore;

    /// <summary>The openers, tried in order. Replaced in tests; the composite software keys and the card follow.</summary>
    public static IReadOnlyList<Opener> Openers { get; set; } = [OpenWithSoftwareKey, OpenWithCompositeKey, OpenWithCard];

    /// <summary>The card's named-envelope opener, supplied by a host that references the hardware-key library (ADR 1246).</summary>
    public static Func<ApplicationPkcs7Mime, IReadOnlyList<(string Issuer, string Serial)>, Func<X509Certificate2, bool>,
        Task<(byte[] Bytes, string ContentType, string? FileName)?>>? CardOpenNamed
    { get; set; }

    /// <summary>The card's raw-envelope opener (a payload key or conversation key), supplied by the host (ADR 1246).</summary>
    public static Func<byte[], IReadOnlyList<(string Issuer, string Serial)>, Func<X509Certificate2, bool>,
        Task<byte[]?>>? CardOpenRaw
    { get; set; }

    /// <summary>The card's content-key opener for range decryption, supplied by the host (ADR 1246).</summary>
    public static Func<byte[], IReadOnlyList<(string Issuer, string Serial)>, Func<X509Certificate2, bool>,
        Task<Alcifra.Keys.Envelopes.EnvelopeContentKey?>>? CardOpenContentKey
    { get; set; }

    /// <summary>The message for "no key is present", supplied by the host's card library; a neutral sentence otherwise.</summary>
    public static Func<string> CardMissingReason { get; set; } =
        static () => "no certificate on this computer holds the key it was addressed to, and no card or token is reachable";

    private static Task<(byte[] Bytes, string ContentType, string? FileName)?> OpenWithCard(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted) =>
        CardOpenNamed is { } open
            ? open(enveloped, recipients, admitted)
            : Task.FromResult<(byte[] Bytes, string ContentType, string? FileName)?>(null);

    /// <summary>
    /// The software openers alone: the manual capture's headless strict figures (#2590) use this so a capture run
    /// never touches the machine's card reader or raises a PIN prompt it cannot answer. Production keeps the full list.
    /// </summary>
    public static IReadOnlyList<Opener> SoftwareOpeners => [OpenWithSoftwareKey, OpenWithCompositeKey];

    /// <summary>The user's software composite keys (#2710, slice 4) — loaded from <see cref="CompositeKeyStore"/> unless a test replaces this.</summary>
    public static Func<IReadOnlyList<Alcifra.ApiClient.SoftwareCompositeKey>> CompositeKeys { get; set; } = CompositeKeyStore.Load;

    /// <summary>
    /// Returns the document inside the envelope and its real content type, or the input unchanged.
    /// </summary>
    /// <remarks>
    /// The INNER content type is returned, because that is what the caller renders: the outer
    /// <c>application/pkcs7-mime</c> describes the wrapper, and a PDF announced as pkcs7-mime would be
    /// sniffed, mis-rendered or refused by every consumer downstream.
    /// </remarks>
    /// <summary>
    /// Whether a served response IS a CMS envelope — the same test <see cref="OpenAsync"/> makes, exposed so a
    /// caller can record that what it is holding came out of one (#1450).
    /// </summary>
    /// <remarks>
    /// Defined once and used by both, because the alternative is a second copy of the content-type test that
    /// agrees today: the card-removal path decides whether to discard content by asking this, so a drift between
    /// the two would either blank plaintext documents or leave a decrypted one on an unattended screen.
    /// </remarks>
    public static bool IsEnvelope(string contentType) => Alcifra.ApiClient.Envelopes.IsEnvelope(contentType);

    public static async Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] served, string contentType) =>
        await OpenNamedAsync(served, contentType) is var (bytes, type, _) ? (bytes, type) : default;

    /// <summary>The same opening, also handing on the file name sealed with the document (#2312), null where none was.</summary>
    public static Task<(byte[] Bytes, string ContentType, string? FileName)> OpenNamedAsync(byte[] served, string contentType) =>
        OpenCoreAsync(served, contentType, sessionAdmission: true);

    /// <summary>
    /// Opens an envelope whose audience IS its own recipient list — the key envelope of a <c>.alcifra</c> archive, which
    /// is opened with NO session at all (ADR 0961, owner 2026-12-03).
    /// </summary>
    /// <remarks>
    /// ADR 0969's gate asks the session which keys are the user's. An archive opened from the logon window has no
    /// session, deliberately — opening one IS the alternative to logging in — so the question would answer "unknown"
    /// and refuse the very key the archive was made for. The cover has already verified against the installation's
    /// signing keys (a foreign or tampered archive never reaches here), so the recipient list it carries is the
    /// audience the installation itself wrote: a key the envelope names is admitted, and nothing else is.
    /// </remarks>
    public static async Task<(byte[] Bytes, string ContentType)> OpenSelfAddressedAsync(byte[] served, string contentType) =>
        await OpenCoreAsync(served, contentType, sessionAdmission: false) is var (bytes, type, _) ? (bytes, type) : default;

    private static async Task<(byte[] Bytes, string ContentType, string? FileName)> OpenCoreAsync(
        byte[] served, string contentType, bool sessionAdmission)
    {
        if (!IsEnvelope(contentType))
        {
            return (served, contentType, null);
        }

        var enveloped = SmimeEnvelope.Unwrap(served);

        // WHO IS THIS FOR — read once, from public data, before any opener reaches for a key. Both openers
        // need the answer and both used to work it out themselves, which meant decoding the same CMS twice and,
        // worse, two separate places that could drift on what counts as a match.
        var recipients = EnvelopeRecipients.Of(enveloped);

        EnrolledKeysAnswer enrolled;
        if (sessionAdmission)
        {
            // ONLY THE SIGNED-IN USER'S KEYS (ADR 0969): an administrator who may download another user's client-sealed
            // items must not open them with that user's token in the reader. Unknown enrolled keys refuse every key,
            // before any.
            enrolled = await SignedIn(CancellationToken.None);
            if (enrolled.Keys is null)
            {
                throw new EnvelopeStaysSealedException("the keys enrolled for you could not be checked", SealedOutcome.Unknown);
            }
        }
        else
        {
            // The archive's own recipients ARE the admitted set (see OpenSelfAddressedAsync): an EnrolledKey is just an
            // issuer/serial pair, so the envelope's list stands in for the session's answer, and Judge below judges a
            // refusal against the same set the envelope names.
            enrolled = SelfAddressed(recipients);
        }

        bool Admitted(X509Certificate2 certificate) => SealedContent.Admits(certificate, enrolled);

        foreach (var opener in Openers)
        {
            if (await opener(enveloped, recipients, Admitted) is { } opened)
            {
                return opened;
            }
        }

        // Every opener declined, so the remedy depends on WHICH of the three things is missing — and saying
        // "this is not yours" when the reader simply has no reader plugged in sends them to their
        // administrator instead of to their pocket (#1353's acceptance point 3).
        //
        // And the preview SHOWS which (ADR 0969): it used to say "Loading…" for ever while the reason went to the status
        // line. Each refusal carries the recipients, so the preview can judge them against the user's whole enrolled set
        // (SealedContent.ResolveAsync, shared with the phone); what is decided here is only what the keys present say.
        throw Refusal(recipients, enrolled);
    }

    /// <summary>
    /// Opens a BARE CMS envelope — one that carries a key rather than a document — with the audience its own recipient
    /// list names, and no session to ask: the <c>.alcifra</c> archive's payload-key envelope (ADR 0961, owner 2026-12-03).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Same admission rule as <see cref="OpenSelfAddressedAsync"/> — the verified cover's recipients are the audience —
    /// but the content comes back AS IT IS. The archive's envelope holds a raw payload KEY, not a MIME part; parsing it
    /// as one is what aborted the desktop mid-walk ("MimeEntity.Load" over 32 bytes).
    /// </para>
    /// <para>
    /// Software first (no PIN, no hardware), the card second (ADR 0832), exactly as for a document; both openers are
    /// told the admitted set first, so a card the envelope does not name is never asked for a PIN.
    /// </para>
    /// </remarks>
    public static async Task<byte[]> OpenRawSelfAddressedAsync(byte[] cms, CancellationToken cancellationToken = default)
    {
        var recipients = EnvelopeRecipients.Of(cms);
        var enrolled = SelfAddressed(recipients);
        bool Admitted(X509Certificate2 certificate) => SealedContent.Admits(certificate, enrolled);

        var candidates = EnvelopeRecipients.AddressedTo(recipients, Keys()).Where(Admitted).ToList();
        if (SoftwareKeyEnvelope.TryOpenRaw(cms, candidates,
                (certificate, e) => ApiClientSettings.Logger.LogDebug("Skipping certificate {Subject}: {Reason}", certificate.Subject, e.Message)) is { } software)
        {
            return software;
        }

        if (CardOpenRaw is { } cardOpen && await cardOpen(cms, recipients, Admitted) is { } card)
        {
            return card;
        }

        throw Refusal(recipients, enrolled);
    }

    /// <summary>
    /// Opens a BARE CMS envelope with a SOFTWARE key ONLY, without ever prompting for a card. Used where a write
    /// should happen best-effort in the background (ADR 1270: adding a generated preview to an existing offline
    /// cache) and a PIN dialog must not appear for a cache the user did not ask to open; null when no software key
    /// opens it.
    /// </summary>
    public static byte[]? TryOpenRawSoftwareOnly(byte[] cms)
    {
        var recipients = EnvelopeRecipients.Of(cms);
        var enrolled = SelfAddressed(recipients);
        var candidates = EnvelopeRecipients.AddressedTo(recipients, Keys())
            .Where(certificate => SealedContent.Admits(certificate, enrolled))
            .ToList();
        return SoftwareKeyEnvelope.TryOpenRaw(cms, candidates,
            (certificate, e) => ApiClientSettings.Logger.LogDebug("Skipping certificate {Subject}: {Reason}", certificate.Subject, e.Message));
    }

    /// <summary>
    /// The local reader certificates that match an envelope's recipient list (ADR 1270 §4): what a generated preview
    /// is sealed to inside an offline cache — the same audience the cache key and the server sidecars are sealed to.
    /// Clones are returned so the caller owns them.
    /// </summary>
    public static IReadOnlyList<X509Certificate2> ReaderCertificatesForRecipients(
        IReadOnlyList<(string Issuer, string Serial)> recipients)
    {
        var enrolled = SelfAddressed(recipients);
        var all = LocalReaderCertificates();
        var matching = all.Where(certificate => SealedContent.Admits(certificate, enrolled)).ToList();
        foreach (var certificate in all.Where(certificate => !matching.Contains(certificate)))
        {
            certificate.Dispose();
        }

        return matching;
    }

    /// <summary>
    /// The local reader certificates the archive cover names (by thumbprint): software keys, composite keys and cards
    /// last seen — the certificates a working store key may be sealed to. Clones are returned so the caller owns them.
    /// </summary>
    public static IReadOnlyList<X509Certificate2> ReaderCertificatesFor(Alcifra.SealedArchive.ArchiveCover cover)
    {
        var wanted = cover.Recipients.Select(r => r.Thumbprint).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return LocalReaderCertificates(wanted);
    }

    /// <summary>The SHA-256 thumbprint, uppercase hex, as covers and the certificate registry name a certificate.</summary>
    public static string Sha256Thumbprint(X509Certificate2 certificate) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(certificate.RawData));

    /// <summary>The local reader certificates this device holds (software, composite and cards last seen), as owned clones.</summary>
    public static IReadOnlyList<X509Certificate2> LocalReaderCertificates() => LocalReaderCertificates(wanted: null);

    private static IReadOnlyList<X509Certificate2> LocalReaderCertificates(IReadOnlySet<string>? wanted)
    {
        var found = new List<X509Certificate2>();
        void Add(X509Certificate2 certificate)
        {
            // Cover recipients are named by SHA-256 thumbprint (ADR 0793); X509Certificate2.Thumbprint is SHA-1.
            var thumbprint = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(certificate.RawData));
            if ((wanted is null || wanted.Contains(thumbprint))
                && !found.Any(c => string.Equals(
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(c.RawData)), thumbprint, StringComparison.OrdinalIgnoreCase)))
            {
                found.Add(X509CertificateLoader.LoadCertificate(certificate.RawData));
            }
        }

        foreach (var certificate in Keys())
        {
            Add(certificate);
        }

        var composite = CompositeKeys();
        try
        {
            foreach (var key in composite)
            {
                if (key.HasCertificate)
                {
                    Add(key.Certificate);
                }
            }
        }
        finally
        {
            foreach (var key in composite)
            {
                key.Dispose();
            }
        }

        foreach (var certificate in CardCertificatesSeen())
        {
            Add(certificate);
        }

        return found;
    }

    /// <summary>The envelope's own recipients as the admitted set, standing in for a session's answer where there is none.</summary>
    public static EnrolledKeysAnswer SelfAddressed(IReadOnlyList<(string Issuer, string Serial)> recipients) =>
        new([.. recipients.Select(r => new EnrolledKey(r.Issuer, r.Serial, Label: string.Empty))]);

    /// <summary>
    /// What no admitted key opening an envelope means, for the documents' funnel and the Messages tab alike: a cancelled
    /// PIN prompt, or the state the shared rule names (<see cref="SealedContent.Judge"/>).
    /// </summary>
    public static Exception Refusal(IReadOnlyList<(string Issuer, string Serial)> recipients, EnrolledKeysAnswer enrolled)
    {
        var composite = CompositeKeys();
        try
        {
            var outcome = SealedContent.Judge(recipients,
                [.. Keys().Cast<X509Certificate2>(), .. composite.Select(k => k.Certificate), .. CardCertificatesSeen()], enrolled);
            return outcome.State == SealedContentState.Sealed && PromptDeclined()
                ? new KeyPromptCancelledException(outcome)
                : new EnvelopeStaysSealedException(CardMissingReason(), outcome);
        }
        finally
        {
            foreach (var key in composite)
            {
                key.Dispose();
            }
        }
    }

    /// <summary>
    /// The signed-in user's enrolled keys (ADR 0969): set at sign-in to that session's <see cref="SignedInKeys"/>, and
    /// back to "unknown" at sign-out, so no key is used outside a session. Replaced in tests.
    /// </summary>
    public static Func<CancellationToken, Task<EnrolledKeysAnswer>> SignedIn { get; set; } = NoSession;

    /// <summary>No session: nothing is known, so no key is used.</summary>
    public static Task<EnrolledKeysAnswer> NoSession(CancellationToken cancellationToken) => Task.FromResult(EnrolledKeysAnswer.Unknown);

    /// <summary>The certificates on the cards the last read found in a reader. Supplied by the host and replaced in tests.</summary>
    public static Func<IReadOnlyList<X509Certificate2>> CardCertificatesSeen { get; set; } = static () => [];

    /// <summary>Whether a PIN prompt was cancelled and is remembered. Supplied by the host and replaced in tests.</summary>
    public static Func<bool> PromptDeclined { get; set; } = static () => false;

    /// <summary>The user's own certificate store — the platform path, proven before any token is involved.</summary>
    /// <remarks>
    /// Only certificates WITH a private key: the public half is what gets registered with the server, and a
    /// store full of public certificates would make every failure look like a wrong-recipient failure.
    /// </remarks>
    private static X509Certificate2Collection FromUserStore()
    {
        var found = new X509Certificate2Collection();
        try
        {
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            foreach (var certificate in store.Certificates)
            {
                if (certificate.HasPrivateKey)
                {
                    found.Add(certificate);
                }
            }
        }
        catch (CryptographicException)
        {
            // A platform with no usable store is not an error here — it is the case the card reader exists
            // for, and the caller's message already names what is missing.
        }

        return found;
    }

    /// <summary>
    /// The composite opener (#2710, slice 4): the user's software post-quantum keys, tried before the card because they
    /// need no PIN. Only keys the envelope is addressed to AND the session admits (ADR 0969) are touched.
    /// </summary>
    private static Task<(byte[] Bytes, string ContentType, string? FileName)?> OpenWithCompositeKey(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted)
    {
        var cms = SmimeEnvelope.Cms(enveloped);
        foreach (var key in CompositeKeys())
        {
            var certificate = key.Certificate;
            if (!EnvelopeRecipients.Matches(certificate, recipients) || !admitted(certificate))
            {
                continue;
            }

            try
            {
                var content = Alcifra.Keys.Envelopes.EnvelopeOpener.Open(cms, key).Content;
                return Task.FromResult<(byte[] Bytes, string ContentType, string? FileName)?>(SmimeEnvelope.Opened(content));
            }
            catch (Exception e) when (e is Alcifra.Keys.Envelopes.EnvelopeException or CryptographicException)
            {
                ApiClientSettings.Logger.LogDebug("Composite key {Subject} did not open the envelope: {Reason}", certificate.Subject, e.Message);
            }
        }

        return Task.FromResult<(byte[] Bytes, string ContentType, string? FileName)?>(null);
    }

    /// <summary>The software opener: MimeKit over the certificates this machine holds with their private keys.</summary>
    private static Task<(byte[] Bytes, string ContentType, string? FileName)?> OpenWithSoftwareKey(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted) =>
        Task.FromResult(SoftwareKey(enveloped, recipients, admitted));

    private static (byte[] Bytes, string ContentType, string? FileName)? SoftwareKey(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted)
    {
        // ONLY the certificates this envelope is actually addressed to, decided BEFORE any private key is
        // touched. A CMS envelope names its recipients by issuer and serial in the clear, so "is this mine?"
        // is answerable with no key material at all.
        //
        // WHY THAT MATTERS, and it is not an optimisation. MimeKit's context needs the PRIVATE KEY to build a
        // decryptor, so importing a certificate asks the platform to hand that key over — and on macOS that
        // means a keychain authorization prompt. Importing everything and asking afterwards therefore made a
        // document addressed to a CARD raise prompts for unrelated software certificates before the card was
        // ever consulted. Asking the envelope first means a card-addressed document touches the keychain not
        // at all.
        //
        // And only the signed-in user's own (ADR 0969): a certificate in this store that is somebody else's enrolled key
        // is not touched.
        var candidates = EnvelopeRecipients.AddressedTo(recipients, Keys()).Where(admitted).ToList();

        // The opening itself is the shared one (Alcifra.ApiClient.SoftwareKeyEnvelope), which `alcifra inspect --try-open`
        // uses too; a certificate the platform will not hand over is skipped there, so the card is still the way in.
        return Alcifra.ApiClient.SoftwareKeyEnvelope.TryOpenNamed(enveloped, candidates,
            (certificate, e) => ApiClientSettings.Logger.LogDebug("Skipping certificate {Subject}: {Reason}", certificate.Subject, e.Message));
    }
}

/// <summary>The standard envelope opener as the shared content funnel sees it (ADR 0917, ADR 1246): the certificate store, then the card (or whatever the host installed).</summary>
public sealed class StandardEnvelopeOpener : IEnvelopeOpener
{
    public static readonly StandardEnvelopeOpener Instance = new();

    public Task<(byte[] Bytes, string ContentType)> OpenAsync(byte[] envelope, string contentType) =>
        EnvelopeOpener.OpenAsync(envelope, contentType);

    public Task<(byte[] Bytes, string ContentType, string? FileName)> OpenNamedAsync(byte[] envelope, string contentType) =>
        EnvelopeOpener.OpenNamedAsync(envelope, contentType);
}
