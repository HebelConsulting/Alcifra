using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Security.Cryptography.Xml;
using CAManagement.Pkcs11.DataStructures;
using MimeKit;
using MimeKit.Cryptography;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.Keys.Envelopes;

namespace Alcifra.HardwareKeys;

/// <summary>
/// Opens a CMS envelope with the key on a card, which never leaves it (#1353, ADR 0832).
/// </summary>
/// <remarks>
/// <para>
/// The card performs exactly ONE operation: <c>C_Decrypt(CKM_RSA_PKCS)</c> over the 256-byte encrypted
/// content-encryption key. Everything else — finding the recipient, decrypting the content, parsing the
/// document back out — happens here in software, over a key that existed for microseconds.
/// </para>
/// <para>
/// <b>PKCS#1 v1.5, not OAEP.</b> CMS key transport is <c>rsaEncryption</c>, and the mechanism is therefore
/// <c>CKM_RSA_PKCS</c>. <c>DecryptRsaOaep</c> is the wrong primitive here and is the one that looks right.
/// </para>
/// <para>
/// <b>The IV is PARSED, not hunted.</b> .NET's <c>EnvelopedCms.ContentEncryptionAlgorithm.Parameters</c> comes
/// back EMPTY for AES-CBC — measured, repeatedly — so the initialisation vector has to be read from the CMS
/// itself. The first working version found it by scanning the DER for the AES OID and stepping over the two
/// bytes after it, which happens to work and would fail silently the first time anything about the encoding
/// moved. This reads the structure instead.
/// </para>
/// </remarks>
public static class CardEnvelopeOpener
{
    /// <summary>Opens the envelope with the card, or declines when the card cannot be the recipient.</summary>
    public static async Task<(byte[] Bytes, string ContentType)?> TryOpen(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted) =>
        await TryOpenNamed(enveloped, recipients, admitted) is { } opened ? (opened.Bytes, opened.ContentType) : null;

    /// <summary>The same opening, also handing on the file name sealed with the document (#2312).</summary>
    public static async Task<(byte[] Bytes, string ContentType, string? FileName)?> TryOpenNamed(
        ApplicationPkcs7Mime enveloped, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted)
    {
        if (enveloped.Content is null)
        {
            return null;
        }

        // What comes out is the inner MIME entity the server enveloped — a part with the document's real content
        // type and file name, which is the whole reason the funnel returns a type at all.
        return await TryOpenRawAsync(SmimeEnvelope.Cms(enveloped), recipients, admitted) is { } inner ? SmimeEnvelope.Opened(inner) : null;
    }

    /// <summary>
    /// Opens a BARE CMS envelope with the card and hands back its content as it is — not a document, but, say, a
    /// Messenger conversation key or file (core #1813), which the server never wraps in MIME. Null declines.
    /// </summary>
    /// <param name="admitted">Whether a certificate's key may be used: enrolled for the signed-in user (ADR 0969). Asked
    /// before the session that prompts for the PIN is opened, so somebody else's card is never asked for one.</param>
    public static Task<byte[]?> TryOpenRawAsync(
        byte[] cms, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted) =>
        TryOnCardAsync(recipients, admitted, (session, keyId, certificate) => Unwrap(session, cms, keyId, certificate));

    /// <summary>
    /// Opens the CONTENT KEY of a stored envelope from its prefix with the key on a card (#2316): the card still
    /// performs the one private operation; decryption of the content happens in software, range by range. Null
    /// declines.
    /// </summary>
    public static Task<EnvelopeContentKey?> TryOpenContentKeyAsync(
        byte[] prefix, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted) =>
        TryOnCardAsync(recipients, admitted, (session, keyId, certificate) => OpenContentKey(session, prefix, keyId, certificate));

    private static async Task<T?> TryOnCardAsync<T>(
        IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted,
        Func<CAManagement.Pkcs11.Pkcs11Session, byte[]?, X509Certificate2, T?> open)
        where T : class
    {
        // IS THIS CARD EVEN THE ADDRESSEE? Asked first, and asked from PUBLIC data — the envelope names its
        // recipients by issuer and serial, and a token's certificates are readable with no login. Only then is
        // a session opened, which is what prompts for the PIN.
        //
        // The order is the whole point. Opening the session first meant a document addressed to a COLLEAGUE
        // asked for the user's PIN and then failed — a credential prompt whose answer was going to be no,
        // which is exactly how people learn to click through prompts.
        if (recipients.Count == 0)
        {
            return null;
        }

        LastSeen = [];   // until this read has looked: a card seen for an earlier read may have left the reader

        // ONE gated critical section for everything that touches the card: reading its certificates, opening
        // the logged-in session, and the unwrap. Not three, because C_Initialize is per PROCESS and a decrypt
        // is two calls with state between them — a preview firing its page render, thumbnails and text layout
        // at once is exactly what found that out (CKR_CRYPTOKI_ALREADY_INITIALIZED, live).
        return await CardModule.UseAsync<T?>(
            async library =>
            {
                // IS THIS CARD EVEN THE ADDRESSEE? From PUBLIC data — the envelope names its recipients and a
                // token's certificates are readable with no login — so the PIN is only ever asked for a
                // document this card can actually open. A prompt whose answer is going to be no is how people
                // learn to click through prompts.
                var onCard = CardCertificates.ReadFromLibrary(library);
                CardModule.Observed(onCard.Count > 0);
                // ACROSS modules: a card one driver cannot read may be read by the next, so what was seen accumulates
                // and is de-duplicated by thumbprint rather than overwritten per module (#2818).
                LastSeen = [.. LastSeen.Concat(onCard.Select(c => c.Certificate)).DistinctBy(c => c.Thumbprint)];

                // EVERY certificate that matched, tried in turn (#1500, owner-decided 2026-09-30). Two cards
                // may be in the reader and BOTH may be addressees — a reader's card and their laptop are one
                // person, and ADR 0842 addresses the whole set — so "the first match" is a choice, and
                // stopping there means a blocked or mistyped card hides one that would have worked.
                //
                // A CHOOSER was declined: every valid recipient opens the same document, so the choice has no
                // outcome the reader can see, and a prompt whose answer changes nothing in front of one that
                // does is how people learn to click through prompts. Instead the PIN prompt NAMES the card,
                // and this moves on.
                var addressed = onCard.Where(c => Selects(c.Certificate, recipients, admitted)).ToList();

                if (addressed.Count == 0)
                {
                    return null;
                }

                SealedOutcome? pinRefusal = null;
                string? pinReason = null;
                foreach (var card in addressed)
                {
                    // A HELD session whose login another program reset is treated as no session (#2041): dropped,
                    // the PIN asked for again, the unwrap run once more. Declined or gone from the reader answers
                    // null, and another card may still hold the key.
                    try
                    {
                        if (await CardLoginRecovery.RunAsync(
                                CardSession.Holds(card.TokenSerial),
                                () => CardSession.OpenAsync(library, card.TokenSerial, card.TokenLabel, card.ObjectLabel),
                                session => open(session, card.KeyId, card.Certificate),
                                () => CardSession.DropHeld(card.TokenSerial),
                                card.TokenSerial) is { } opened)
                        {
                            return opened;
                        }
                    }
                    catch (CardPinRejectedException rejected)
                    {
                        // The card refused the PIN typed for it (#2864): remember why so the caller shows that
                        // rather than "declined, gone, or not its key"; another addressee card may still open it.
                        pinRefusal = PinOutcome(rejected.Failure);
                        pinReason = PinReason(rejected.Failure);
                        ApiClientSettings.Logger.LogDebug(
                            "Card {Serial} refused the PIN ({Failure}), not a key decline; trying the next of {Count}.",
                            card.TokenSerial, rejected.Failure, addressed.Count);
                        continue;
                    }

                    ApiClientSettings.Logger.LogDebug(
                        "Card {Serial} is an addressee but did not open the envelope (declined, gone, or not its key); trying the next of {Count}.",
                        card.TokenSerial, addressed.Count);
                }

                if (pinRefusal is not null)
                {
                    throw new EnvelopeStaysSealedException(pinReason!, pinRefusal);
                }

                return null;
            },
            whenUnavailable: null);
    }

    private static EnvelopeContentKey? OpenContentKey(
        CAManagement.Pkcs11.Pkcs11Session session, byte[] prefix, byte[]? keyId, X509Certificate2 addressedTo)
    {
        try
        {
            if (KeyOperations(session, keyId) is not { } operations)
            {
                throw new CardLoginLostException("the session shows no private key");
            }

            var key = new CardEnvelopeKey(addressedTo, operations.Decrypt, operations.Derive);
            return Alcifra.Keys.Envelopes.EnvelopeOpener.OpenContentKey(prefix, key);
        }
        catch (CardLoginLostException)
        {
            throw;
        }
        catch (CAManagement.Pkcs11.Pkcs11Exception e) when (e.ReturnValue == CK_RV.CKR_USER_NOT_LOGGED_IN)
        {
            throw new CardLoginLostException("the card refused the operation as not logged in", e);
        }
        catch (Exception e) when (e is not EnvelopeRangeUnsupportedException)
        {
            ApiClientSettings.Logger.LogDebug("The card declined to open the envelope's content key: {Reason}", e.Message);
            return null;
        }
    }

    private sealed class CardEnvelopeKey(
        X509Certificate2 certificate, Func<byte[], byte[]> decrypt, Func<byte[], byte[]> derive) : IEnvelopeKey
    {
        public X509Certificate2 Certificate { get; } = certificate;

        public void Unlock()
        {
            // The logged-in session is held by CardSession.
        }

        public byte[] Decrypt(byte[] encryptedKey, RSAEncryptionPadding padding) => decrypt(encryptedKey);

        public byte[] Agree(byte[] originatorPoint) => derive(originatorPoint);
    }

    private static byte[]? Unwrap(
        CAManagement.Pkcs11.Pkcs11Session session,
        byte[] raw,
        byte[]? keyId,
        X509Certificate2 addressedTo)
    {
        var envelopedCms = new EnvelopedCms();
        try
        {
            envelopedCms.Decode(raw);
        }
        catch (CryptographicException)
        {
            return null;
        }

        if (envelopedCms.RecipientInfos.Count == 0)
        {
            return null;
        }

        byte[] contentKey;
        try
        {
            // A PIV card shows its private keys only to a logged-in session, so a session that shows none has lost
            // its login (#2041): measured, this is how a reset by another program surfaces, with no error at all.
            if (KeyOperations(session, keyId) is not { } operations)
            {
                throw new CardLoginLostException("the session shows no private key");
            }

            // OUR OWN RECIPIENT, not the first one in the set (#1500). The server addresses a reader's whole
            // certificate SET (ADR 0842), so an envelope for somebody holding a card AND a laptop carries
            // several RecipientInfos — and measured on a real one, the reader's card was the SECOND: taking
            // the first read the other key's EncryptedKey and routed by the other key's KIND, so an RSA
            // recipient's wrapped key was handed to an EC card. The comment that used to stand here said
            // "the server addresses one reader per response, so taking the first is correct here and would
            // become a lookup the day that changes". This is that day, and this is that lookup.
            var mine = RecipientIndexOf(envelopedCms, addressedTo);
            if (mine < 0)
            {
                // The certificate matched by issuer and serial a moment ago, so this cannot normally happen —
                // it would mean the CMS names the recipient a way EnvelopeRecipients does not read. Declining
                // lets a later opener try, which is the same answer as "not addressed to this card".
                ApiClientSettings.Logger.LogDebug("The envelope's recipients do not name the card certificate that matched it.");
                return null;
            }

            contentKey = ContentKey(envelopedCms, raw, mine, operations.Decrypt, operations.Derive);
        }
        catch (CardLoginLostException)
        {
            throw;   // not "addressed to somebody else": the caller recovers (CardLoginRecovery)
        }
        catch (CAManagement.Pkcs11.Pkcs11Exception e) when (e.ReturnValue == CK_RV.CKR_USER_NOT_LOGGED_IN)
        {
            throw new CardLoginLostException("the card refused the operation as not logged in", e);
        }
        catch (Exception e)
        {
            // The card is present and holds a key, and it still could not unwrap this — which means the
            // envelope was addressed to somebody else. DECLINING lets a later opener try; with the card last
            // in the list, the caller then gets the "which of the three is missing" message.
            ApiClientSettings.Logger.LogDebug("The card declined to unwrap this envelope: {Reason}", e.Message);
            return null;
        }

        return DecryptContent(raw, envelopedCms.ContentInfo.Content, contentKey);
    }

    /// <summary>
    /// Opens <paramref name="raw"/> with the card, THROWING with the reason where the production path declines —
    /// the hardware-key test's path (ADR 0955), which must report the exact failure (a PKCS#11 return value, a
    /// cipher this client does not implement) rather than "not this card".
    /// </summary>
    /// <remarks>
    /// The same key selection and the same recipient routing as <see cref="Unwrap"/>, through the same methods,
    /// so a key that passes the test is a key the document path opens with.
    /// </remarks>
    public static byte[] OpenOnCard(
        CAManagement.Pkcs11.Pkcs11Session session, byte[] raw, byte[]? keyId, X509Certificate2 addressedTo)
    {
        var (decrypt, derive) = KeyOperations(session, keyId)
            ?? throw new EnvelopeNotOpenedException("the key shows no private key once the PIN was accepted");
        return OpenWith(raw, addressedTo, decrypt, derive);
    }

    /// <summary>
    /// Opens <paramref name="raw"/> for <paramref name="addressedTo"/> with the key's private operations passed in —
    /// the card's in production, a software key in a test. Throws <see cref="EnvelopeNotOpenedException"/> or the
    /// operation's own exception on failure.
    /// </summary>
    internal static byte[] OpenWith(
        byte[] raw, X509Certificate2 addressedTo, Func<byte[], byte[]> decryptWrappedKey, Func<byte[], byte[]> deriveSharedSecret)
    {
        var envelopedCms = new EnvelopedCms();
        envelopedCms.Decode(raw);
        var mine = RecipientIndexOf(envelopedCms, addressedTo);
        if (mine < 0)
        {
            throw new EnvelopeNotOpenedException("the envelope is not addressed to this key's certificate");
        }

        return DecryptContent(
            raw, envelopedCms.ContentInfo.Content, ContentKey(envelopedCms, raw, mine, decryptWrappedKey, deriveSharedSecret));
    }

    /// <summary>
    /// The card's two private operations over the key that belongs to the matched certificate, or null when the
    /// session shows no private key at all.
    /// </summary>
    /// <remarks>
    /// Handed back as LAMBDAS, not the handle: NativeULong is a global using alias inside CAManagement (uint on
    /// Windows, ulong on Unix), so a consumer cannot name it in a signature (ADR 0831) — and closing over it keeps
    /// the routing below free of the card entirely, which is what makes it testable without one.
    /// </remarks>
    private static (Func<byte[], byte[]> Decrypt, Func<byte[], byte[]> Derive)? KeyOperations(
        CAManagement.Pkcs11.Pkcs11Session session, byte[]? keyId)
    {
        var keys = session.FindObjects(CK_OBJECT_CLASS.CKO_PRIVATE_KEY);
        if (keys.Count == 0)
        {
            return null;
        }

        // THE KEY THAT BELONGS TO THE MATCHED CERTIFICATE, by CKA_ID (#1500). A PIV token has four key
        // slots, so taking the first is a guess — right by luck on a card where only slot 9D holds a key,
        // and wrong the moment a signing key in 9C comes first. The fallback keeps a token that sets no
        // CKA_ID working, and says so rather than failing silently.
        var key = keys[0];
        if (keyId is { Length: > 0 })
        {
            // AN INDEX, not the handle: an object handle is a CK_ULONG, so FirstOrDefault answers 0 for
            // "not found" — indistinguishable from a real handle of 0 — and the type cannot be named in a
            // nullable to fix that (ADR 0831). The index says "not found" as -1, unambiguously.
            var match = keys.ToList().FindIndex(handle =>
            {
                try
                {
                    return session.GetAttributeValue(handle, CK_ATTRIBUTE_TYPE.CKA_ID)
                        .AsSpan().SequenceEqual(keyId);
                }
                catch (Exception)
                {
                    return false;   // this key will not say what it is; another may
                }
            });

            if (match >= 0)
            {
                key = keys[match];
            }
            else
            {
                ApiClientSettings.Logger.LogDebug(
                    "No private key on the card carries the matched certificate's CKA_ID, so the first of "
                    + "{Count} is used. An unwrap failure after this is likely the wrong key.", keys.Count);
            }
        }

        return (
            wrapped => session.Decrypt(CK_MECHANISM_TYPE.CKM_RSA_PKCS, wrapped, key),
            point => session.DeriveEcdhSecret(point, key));
    }

    /// <summary>
    /// The content-encryption key of recipient <paramref name="mine"/>, ROUTED BY RECIPIENT KIND.
    /// </summary>
    /// <remarks>
    /// The two kinds do not differ in degree. An RSA recipient has the content key WRAPPED to its public key and
    /// carries it in EncryptedKey (PKCS#1 v1.5, so <c>CKM_RSA_PKCS</c>); an elliptic-curve recipient AGREES a
    /// key-encryption key and EncryptedKey holds the content key wrapped under THAT. Reading EncryptedKey and
    /// decrypting it is meaningless for the second — which is why this opener could not read an EC recipient of
    /// any curve before ABI-side work made agreement possible.
    /// </remarks>
    private static byte[] ContentKey(
        EnvelopedCms envelopedCms, byte[] raw, int mine,
        Func<byte[], byte[]> decryptWrappedKey, Func<byte[], byte[]> deriveSharedSecret) =>
        envelopedCms.RecipientInfos[mine] switch
        {
            KeyAgreeRecipientInfo agreed => AgreeContentKey(raw, agreed.EncryptedKey, deriveSharedSecret, mine),
            var transport => decryptWrappedKey(transport.EncryptedKey),
        };

    /// <summary>
    /// Which recipient of <paramref name="envelopedCms"/> is <paramref name="certificate"/>, or -1.
    /// </summary>
    /// <remarks>
    /// By issuer and serial, the same identification <see cref="EnvelopeRecipients"/> uses to decide whether
    /// the card is an addressee at all — so the question that selects the recipient is the question that was
    /// already answered, rather than a second opinion that could differ.
    /// </remarks>
    internal static int RecipientIndexOf(EnvelopedCms envelopedCms, X509Certificate2 certificate)
    {
        for (var i = 0; i < envelopedCms.RecipientInfos.Count; i++)
        {
            if (envelopedCms.RecipientInfos[i].RecipientIdentifier.Value is X509IssuerSerial id
                && EnvelopeRecipients.Matches(certificate, [(id.IssuerName, id.SerialNumber)]))
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>The user-visible state a card's PIN refusal maps to (#2864) — each PIN reason is its own, never the generic decline.</summary>
    internal static SealedOutcome PinOutcome(CardPinFailure failure) => failure switch
    {
        CardPinFailure.WrongLength => new SealedOutcome(SealedContentState.KeyPinLengthRejected),
        CardPinFailure.Incorrect => new SealedOutcome(SealedContentState.KeyPinIncorrect),
        CardPinFailure.Blocked => new SealedOutcome(SealedContentState.KeyPinBlocked),
        _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown PIN refusal."),
    };

    // The English log/status reason; user-facing surfaces use the outcome's localized title and subline.
    private static string PinReason(CardPinFailure failure) => failure switch
    {
        CardPinFailure.WrongLength => "the card rejected the entered PIN's length (it was not verified as a wrong PIN)",
        CardPinFailure.Incorrect => "the card did not accept the PIN",
        CardPinFailure.Blocked => "the card's PIN is blocked",
        _ => "the card refused the PIN",
    };

    /// <summary>
    /// Whether a card's certificate is one to open a logged-in session for — which is what asks for the PIN: an addressee
    /// of the envelope, and enrolled for the signed-in user (ADR 0969). A colleague's card is never asked for its PIN.
    /// </summary>
    internal static bool Selects(
        X509Certificate2 certificate, IReadOnlyList<(string Issuer, string Serial)> recipients, Func<X509Certificate2, bool> admitted) =>
        EnvelopeRecipients.Matches(certificate, recipients) && admitted(certificate);

    /// <summary>
    /// The certificates on the cards the last read found in a reader, empty when it found none (or never looked).
    /// </summary>
    /// <remarks>
    /// What tells "no key present" from "a key present that this envelope is not addressed to" when every opener has
    /// declined (<see cref="SealedContent.Classify"/>): public data, read without a PIN.
    /// </remarks>
    public static IReadOnlyList<X509Certificate2> LastSeen { get; private set; } = [];

    /// <summary>Which of card, reader or registered certificate is missing — the message the reader acts on.</summary>
    /// <remarks>
    /// #1353's acceptance point 3, and the reason it is an acceptance criterion: one generic failure sends
    /// three different people to three wrong places — install software, find your card, or ask an
    /// administrator. Whichever is missing, the sentence has to name it.
    /// </remarks>
    public static string WhatIsMissing() =>
        Missing(CardCertificates.HasConfiguredModule(), CardModule.LastSawToken ?? false);

    /// <summary>The message itself, as a pure function of what was found — so every branch is testable.</summary>
    /// <remarks>
    /// Separated from the probing deliberately: the probing answers differently on every machine (a developer
    /// with a reader, a CI runner with none), so a test over the combined thing would assert whatever the host
    /// happened to have. Splitting it is what makes all three sentences checkable anywhere.
    /// </remarks>
    public static string Missing(bool smartcardSoftware, bool cardPresent) => (smartcardSoftware, cardPresent) switch
    {
        (false, _) => "no certificate on this computer holds the key it was addressed to, and no smartcard "
            + "software is installed to reach one on a card",
        (true, false) => "no certificate on this computer holds the key it was addressed to, and no card or "
            + "token is in a reader",
        _ => "neither this computer nor the card in the reader holds the key it was addressed to",
    };

    /// <summary>
    /// Agrees the content key with <paramref name="deriveSharedSecret"/> and returns the DECRYPTED content —
    /// the whole key-agreement path, with no card and no MIME parsing in it.
    /// </summary>
    /// <remarks>
    /// Split out so the hardware check (<c>--card-envelope-test</c>) exercises exactly what production does.
    /// It stops before the MIME step on purpose: this server wraps an inner MIME entity, but an envelope from
    /// another producer need not, and the point of the check is the CRYPTO agreeing with a standard
    /// implementation rather than our own framing.
    /// </remarks>
    public static byte[] OpenWithAgreement(
        byte[] raw, Func<byte[], byte[]> deriveSharedSecret, int recipientIndex = 0)
    {
        var envelopedCms = new EnvelopedCms();
        envelopedCms.Decode(raw);

        var contentKey = AgreeContentKey(
            raw, envelopedCms.RecipientInfos[recipientIndex].EncryptedKey, deriveSharedSecret, recipientIndex);

        return DecryptContent(raw, envelopedCms.ContentInfo.Content, contentKey);
    }

    /// <summary>The content, decrypted under its own cipher and IV.</summary>
    private static byte[] DecryptContent(byte[] raw, byte[] encryptedContent, byte[] contentKey)
    {
        var (cipherOid, iv) = ReadContentCipher(raw);
        if (cipherOid != AesCbcOid)
        {
            // Anything else is a cipher this client was never told about. Refusing names the reason; guessing
            // would produce bytes that look like a corrupt document.
            throw new EnvelopeNotOpenedException(
                $"the document uses a content cipher this client does not implement ({cipherOid})");
        }

        using var aes = Aes.Create();
        aes.Key = contentKey;
        aes.IV = iv;
        return aes.CreateDecryptor().TransformFinalBlock(encryptedContent, 0, encryptedContent.Length);
    }

    /// <summary>AES-256 key wrap — the key-encryption algorithm an EC recipient's content key is wrapped
    /// under (RFC 3565). Named so the refusal below can say what it did not recognise.</summary>
    private const string Aes256WrapOid = "2.16.840.1.101.3.4.1.45";

    private const string Aes128WrapOid = "2.16.840.1.101.3.4.1.5";

    private const string Aes192WrapOid = "2.16.840.1.101.3.4.1.25";

    /// <summary>
    /// The KDF scheme OIDs, which name the HASH the sender's X9.63 derivation used (RFC 5753 §7.1.4).
    /// </summary>
    /// <remarks>
    /// <b>There is no sensible default here, and assuming one is the mistake this table exists to stop.</b>
    /// OpenSSL emits <c>dhSinglePass-stdDH-sha1kdf-scheme</c> unless told otherwise — so an implementation that
    /// assumed SHA-256 would derive the wrong key against the most likely interoperating producer there is, and
    /// the only symptom would be a failed integrity check with nothing to point at.
    ///
    /// <para>
    /// COFACTOR variants are deliberately absent. For a prime curve of cofactor 1 the arithmetic is the same,
    /// but the PKCS#11 mechanism is not (<c>CKM_ECDH1_COFACTOR_DERIVE</c>), and a card may implement one and
    /// not the other — measured: <c>pkcs11-tool</c>'s default of the cofactor mechanism is rejected outright
    /// for a Montgomery key. Refusing by name beats deriving with the wrong mechanism.
    /// </para>
    /// </remarks>
    /// <summary><c>dhSinglePass-stdDH-hkdf-sha256-scheme</c> (RFC 8418 §7): an X25519 recipient's HKDF-SHA256
    /// derivation (core #1905). Handled BEFORE the X9.63 table, because its shared info and derivation differ.</summary>
    private const string HkdfSha256SchemeOid = "1.2.840.113549.1.9.16.3.19";

    private static readonly Dictionary<string, HashAlgorithmName> KdfSchemes = new(StringComparer.Ordinal)
    {
        ["1.3.133.16.840.63.0.2"] = HashAlgorithmName.SHA1,      // dhSinglePass-stdDH-sha1kdf-scheme
        // sha224kdf (1.3.132.1.11.0) is absent because .NET has no SHA-224 at all — listing it would be a
        // promise the runtime cannot keep, and the refusal above names the OID either way.
        ["1.3.132.1.11.1"] = HashAlgorithmName.SHA256,
        ["1.3.132.1.11.2"] = HashAlgorithmName.SHA384,
        ["1.3.132.1.11.3"] = HashAlgorithmName.SHA512,
    };

    /// <summary>The key-wrap algorithm's KEK length in bytes, or a named refusal.</summary>
    private static int WrapLength(string wrapOid) => wrapOid switch
    {
        Aes128WrapOid => 16,
        Aes192WrapOid => 24,
        Aes256WrapOid => 32,
        _ => throw new EnvelopeNotOpenedException(
            $"the document wraps its content key with an algorithm this client does not implement ({wrapOid})"),
    };

    /// <summary>The OCTET STRING inside the originator key's BIT STRING (RFC 8418 §3.2): the raw X25519 public key.</summary>
    private static byte[] UnwrapOriginatorOctetString(byte[] bitStringContent)
    {
        try
        {
            return new AsnReader(bitStringContent, AsnEncodingRules.DER).ReadOctetString();
        }
        catch (AsnContentException e)
        {
            throw new EnvelopeNotOpenedException("its X25519 originator key is not an OCTET STRING", e);
        }
    }

    /// <summary>
    /// The content-encryption key of an elliptic-curve recipient: agree a shared secret on the card, derive a
    /// key-encryption key from it, and unwrap the content key with that.
    /// </summary>
    /// key-encryption key from it, and unwrap the content key with that.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three steps, and every one of them has to agree with what the sender did or the unwrap's integrity
    /// check fails — which is the design's saving grace: a mistake anywhere here is loud rather than silently
    /// producing a document full of noise.
    /// </para>
    /// <para>
    /// <b>The shared info is the part nobody guesses right.</b> The KDF is not fed the raw wrap OID; it is fed
    /// a DER-encoded <c>ECC-CMS-SharedInfo</c> holding the key-wrap algorithm, the optional user keying
    /// material, and the KEK length IN BITS as a four-byte big-endian integer (RFC 5753 §7.2). Omit the UKM
    /// when the sender sent one, or get the length field wrong, and the derived KEK is simply a different key.
    /// </para>
    /// </remarks>
    /// <param name="deriveSharedSecret">Performs the private half of the agreement over the originator's
    /// public point — the card, in production; a software key in a test.</param>
    internal static byte[] AgreeContentKey(
        byte[] raw, byte[] encryptedKey, Func<byte[], byte[]> deriveSharedSecret, int recipientIndex = 0)
    {
        var (originatorPoint, ukm, kdfSchemeOid, wrapOid) = ReadKeyAgreement(raw, recipientIndex);

        var kekLength = WrapLength(wrapOid);

        // RFC 8418 (core #1905): an X25519 recipient. The originator's key travels as an OCTET STRING inside the
        // BIT STRING, and the derivation is HKDF-SHA256 rather than X9.63; everything after the agreement — the
        // both-spellings keyInfo, the wrap, the integrity check — is the same machinery as the NIST curves.
        if (kdfSchemeOid is HkdfSha256SchemeOid)
        {
            var rawPoint = UnwrapOriginatorOctetString(originatorPoint);
            var xShared = deriveSharedSecret(rawPoint);
            if (xShared.Length == 0 || Array.TrueForAll(xShared, static b => b == 0))
            {
                // RFC 7748 §6: the all-zero shared secret MUST be rejected (a low-order originator key).
                throw new EnvelopeNotOpenedException("the X25519 agreement produced the all-zero shared secret; the originator key is not usable");
            }

            foreach (var (spelling, sharedInfo) in SharedInfoSpellings(wrapOid, ukm, kekLength * 8))
            {
                var kek = KeyAgreementCrypto.HkdfSha256(xShared, ukm, sharedInfo, kekLength);
                try
                {
                    var contentKey = KeyAgreementCrypto.UnwrapKey(kek, encryptedKey);
                    ApiClientSettings.Logger.LogDebug("The envelope's HKDF key agreement used the {Spelling} keyInfo encoding.", spelling);
                    return contentKey;
                }
                catch (CryptographicException)
                {
                    // Not this spelling; the shared refusal below reports it.
                }
            }

            throw new EnvelopeNotOpenedException(
                "the content key did not unwrap under either encoding of the key-agreement shared info, so the "
                + "key this agreement derived is not the one it was wrapped with");
        }

        if (!KdfSchemes.TryGetValue(kdfSchemeOid, out var kdfHash))
        {
            throw new EnvelopeNotOpenedException(
                $"the document derives its key with a scheme this client does not implement ({kdfSchemeOid})");
        }


        // The card does the one thing only it can: the private half of the agreement. Everything after this is
        // managed code, which is what keeps it testable against published vectors — and it happens ONCE,
        // before the loop below, because the card operation is the expensive and user-visible part.
        var sharedSecret = deriveSharedSecret(originatorPoint);

        // BOTH SPELLINGS OF keyInfo, because real producers disagree about one byte string and the derived
        // key differs (#1498). RFC 3565 says an AES key wrap's AlgorithmIdentifier carries NO parameters,
        // OpenSSL writes it that way, and this client derived only that form — but BouncyCastle writes an
        // explicit NULL, and BouncyCastle is what the encryption service produces CMS with (its ADR 0018).
        // Measured: every algorithm matched, the structure parsed, and the unwrap failed its integrity check,
        // which reads as a wrong key rather than as a disagreement about encoding.
        //
        // TRYING BOTH IS SAFE, and that is the argument rather than mere convenience: RFC 3394 prepends a
        // known integrity value, so a KEK derived from the wrong shared info fails a comparison instead of
        // producing plausible bytes. There is exactly one spelling that can succeed, so this cannot silently
        // pick the wrong one — which is what makes a loop acceptable where guessing a cipher would not be.
        foreach (var (spelling, sharedInfo) in SharedInfoSpellings(wrapOid, ukm, kekLength * 8))
        {
            var kek = KeyAgreementCrypto.DeriveKeyEncryptionKey(
                sharedSecret, sharedInfo, kekLength, kdfHash);
            try
            {
                var contentKey = KeyAgreementCrypto.UnwrapKey(kek, encryptedKey);
                ApiClientSettings.Logger.LogDebug("The envelope's key agreement used the {Spelling} keyInfo encoding.", spelling);
                return contentKey;
            }
            catch (CryptographicException)
            {
                // Not this spelling. The last one rethrows below with the message a reader can act on.
            }
        }

        throw new EnvelopeNotOpenedException(
            "the content key did not unwrap under either encoding of the key-agreement shared info, so the "
            + "key this agreement derived is not the one it was wrapped with");
    }

    /// <summary>
    /// The <c>ECC-CMS-SharedInfo</c> as each real producer writes it — RFC-correct first.
    /// </summary>
    /// <remarks>
    /// The difference is whether <c>keyInfo</c>'s AlgorithmIdentifier carries an explicit NULL for its
    /// parameters. RFC 3565 §2.2 says it must be ABSENT for an AES key wrap, and that form is tried first
    /// because it is the standard's; BouncyCastle writes the NULL, and a client that rejects what a common
    /// library produces is a client that cannot open real documents.
    /// </remarks>
    private static IEnumerable<(string Spelling, byte[] SharedInfo)> SharedInfoSpellings(
        string keyWrapOid, byte[]? ukm, int kekLengthBits) =>
    [
        ("RFC 3565 (no parameters)", EccCmsSharedInfo(keyWrapOid, ukm, kekLengthBits)),
        ("explicit NULL parameters", EccCmsSharedInfo(keyWrapOid, ukm, kekLengthBits, nullParameters: true)),
    ];

    /// <summary>
    /// The <c>ECC-CMS-SharedInfo</c> the KDF is fed (RFC 5753 §7.2).
    /// </summary>
    /// <remarks>
    /// <code>
    /// ECC-CMS-SharedInfo ::= SEQUENCE {
    ///     keyInfo      AlgorithmIdentifier,        -- the KEY WRAP algorithm, not the content cipher
    ///     entityUInfo  [0] EXPLICIT OCTET STRING OPTIONAL,   -- the UKM, verbatim, when present
    ///     suppPubInfo  [2] EXPLICIT OCTET STRING }           -- KEK length in BITS, 4 bytes, big-endian
    /// </code>
    /// The tags are 0 and <b>2</b> — there is no [1]. Writing [1] for suppPubInfo produces a structure that
    /// encodes perfectly and derives a different key, with nothing to point at but a failed integrity check.
    /// <para>
    /// <c>keyInfo</c>'s parameters are where producers disagree, and the consequence is exact: absent versus
    /// an explicit NULL is two different byte strings hashed into two different keys. RFC 3565 §2.2 says
    /// ABSENT for an AES key wrap and OpenSSL writes it that way — but <b>BouncyCastle writes the NULL</b>,
    /// and it is what the encryption service produces CMS with, so a client that derives only the RFC form
    /// cannot open the envelopes this product itself sends (#1498). Hence <paramref name="nullParameters"/>
    /// and the caller that tries both.
    /// </para>
    /// </remarks>
    internal static byte[] EccCmsSharedInfo(
        string keyWrapOid, byte[]? ukm, int kekLengthBits, bool nullParameters = false)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier(keyWrapOid);
                if (nullParameters)
                {
                    // BouncyCastle's spelling. See SharedInfoSpellings for why both are produced rather than
                    // one being declared correct and the other rejected.
                    writer.WriteNull();
                }
            }

            if (ukm is { Length: > 0 })
            {
                using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true)))
                {
                    writer.WriteOctetString(ukm);
                }
            }

            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, isConstructed: true)))
            {
                writer.WriteOctetString(
                [
                    (byte)(kekLengthBits >> 24), (byte)(kekLengthBits >> 16),
                    (byte)(kekLengthBits >> 8), (byte)kekLengthBits,
                ]);
            }
        }

        return writer.Encode();
    }

    /// <summary>
    /// The originator's ephemeral public point, the user keying material and the key-wrap OID, read out of the
    /// CMS structure.
    /// </summary>
    /// <remarks>
    /// <code>
    /// KeyAgreeRecipientInfo ::= SEQUENCE {
    ///     version, originator [0] EXPLICIT OriginatorIdentifierOrKey,
    ///     ukm [1] EXPLICIT OCTET STRING OPTIONAL,
    ///     keyEncryptionAlgorithm AlgorithmIdentifier, recipientEncryptedKeys }
    /// -- and keyEncryptionAlgorithm NESTS the key wrap inside its parameters:
    /// --   SEQUENCE { algorithm dhSinglePass-stdDH-shaXkdf-scheme,
    /// --              parameters SEQUENCE { algorithm id-aesNNN-wrap } }
    /// OriginatorIdentifierOrKey ::= CHOICE { ..., originatorKey [1] OriginatorPublicKey }
    /// OriginatorPublicKey ::= SEQUENCE { algorithm AlgorithmIdentifier, publicKey BIT STRING }
    /// </code>
    /// <para>
    /// Read from the RAW bytes rather than from <c>KeyAgreeRecipientInfo</c>'s properties because .NET does not
    /// surface the UKM at all — and the UKM is an input to the KDF, so a recipient that carries one cannot be
    /// opened without it. The same reason <c>ReadContentCipher</c> above exists.
    /// </para>
    /// <para>
    /// The point comes out of a BIT STRING, so it is the uncompressed <c>04||X||Y</c> form directly — NOT the
    /// DER SubjectPublicKeyInfo that a PEM public key would give, which is what <c>DeriveEcdhSecret</c> would
    /// reject.
    /// </para>
    /// </remarks>
    internal static (byte[] OriginatorPoint, byte[]? Ukm, string KdfSchemeOid, string KeyWrapOid)
        ReadKeyAgreement(byte[] cms, int recipientIndex = 0)
    {
        try
        {
            var contentInfo = new AsnReader(cms, AsnEncodingRules.BER).ReadSequence();
            contentInfo.ReadObjectIdentifier();
            var envelopedData = contentInfo
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))
                .ReadSequence();

            envelopedData.ReadInteger();
            if (envelopedData.PeekTag().TagClass == TagClass.ContextSpecific)
            {
                envelopedData.ReadEncodedValue(); // originatorInfo
            }

            // THE RECIPIENT AT THIS POSITION, because a set may hold several and ours need not be first
            // (#1500). Each earlier element is read and discarded rather than parsed: a KeyTrans recipient is
            // an untagged SEQUENCE and a KeyAgree one is tagged [1], so parsing the wrong one throws rather
            // than misreading — but throwing reads as "its key-agreement structure could not be read", which
            // sends a reader looking at the envelope instead of at the position.
            //
            // Position rather than a match inside the structure: EnvelopedCms.RecipientInfos enumerates the
            // set in order, so the caller's index aligns with it. That holds while each KeyAgree info carries
            // ONE RecipientEncryptedKey, which is what both producers here write; an info bundling several
            // recipients under one originator key would need the inner list walked as well.
            var recipients = envelopedData.ReadSetOf();
            for (var skipped = 0; skipped < recipientIndex; skipped++)
            {
                recipients.ReadEncodedValue();
            }

            var recipient = recipients
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true));

            recipient.ReadInteger(); // version, always 3 for a key-agreement recipient

            var originatorKey = recipient
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: false));

            originatorKey.ReadSequence();   // the ephemeral key's own algorithm identifier, not ours to check
            var point = originatorKey.ReadBitString(out _);

            byte[]? ukm = null;
            if (recipient.PeekTag() == new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true))
            {
                ukm = recipient
                    .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, isConstructed: true))
                    .ReadOctetString();
            }

            // TWO OIDs, one nested in the other's parameters — and reading only the outer one was this
            // implementation's own bug, caught by a real OpenSSL envelope: the outer names the KDF hash, the
            // INNER names the key wrap. Taking the outer as the wrap OID makes every envelope look like it
            // used an algorithm this client does not implement.
            var keyEncryption = recipient.ReadSequence();
            var kdfScheme = keyEncryption.ReadObjectIdentifier();
            var wrap = keyEncryption.ReadSequence().ReadObjectIdentifier();

            return (point, ukm, kdfScheme, wrap);
        }
        catch (AsnContentException e)
        {
            throw new EnvelopeNotOpenedException("its key-agreement structure could not be read", e);
        }
    }

    private const string AesCbcOid = "2.16.840.1.101.3.4.1.42";

    /// <summary>
    /// The content cipher and its initialisation vector, read out of the CMS structure.
    /// </summary>
    /// <remarks>
    /// <code>
    /// ContentInfo          ::= SEQUENCE { contentType OID, [0] EXPLICIT EnvelopedData }
    /// EnvelopedData        ::= SEQUENCE { version, [0] originatorInfo OPTIONAL, recipientInfos SET,
    ///                                     encryptedContentInfo EncryptedContentInfo, ... }
    /// EncryptedContentInfo ::= SEQUENCE { contentType OID, contentEncryptionAlgorithm AlgorithmIdentifier,
    ///                                     [0] IMPLICIT encryptedContent OCTET STRING OPTIONAL }
    /// AlgorithmIdentifier  ::= SEQUENCE { algorithm OID, parameters ANY }  -- for AES-CBC, an OCTET STRING IV
    /// </code>
    /// BER rather than DER, because that is what CMS permits and what a producer may emit.
    /// </remarks>
    internal static (string CipherOid, byte[] Iv) ReadContentCipher(byte[] cms)
    {
        try
        {
            var contentInfo = new AsnReader(cms, AsnEncodingRules.BER).ReadSequence();
            contentInfo.ReadObjectIdentifier();
            var envelopedData = contentInfo
                .ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, isConstructed: true))
                .ReadSequence();

            envelopedData.ReadInteger();
            if (envelopedData.PeekTag().TagClass == TagClass.ContextSpecific)
            {
                envelopedData.ReadEncodedValue(); // originatorInfo, which this server does not send
            }

            envelopedData.ReadSetOf();
            var encryptedContentInfo = envelopedData.ReadSequence();
            encryptedContentInfo.ReadObjectIdentifier();

            var algorithm = encryptedContentInfo.ReadSequence();
            return (algorithm.ReadObjectIdentifier(), algorithm.ReadOctetString());
        }
        catch (AsnContentException e)
        {
            throw new EnvelopeNotOpenedException("its encrypted structure could not be read", e);
        }
    }
}
