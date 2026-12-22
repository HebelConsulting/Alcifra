using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using Alcifra.ApiClient.Offline;
using Alcifra.Keys.Envelopes;
using Alcifra.Messenger.Client;
using EnvelopeOpener = Alcifra.ApiClient.Offline.EnvelopeOpener;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Opens the Messenger's sealed keys and files with a key this machine can reach (core #1813): a bare CMS envelope
/// addressed to the reader's certificates, which the server never wraps in MIME. The same keys, in the same order, as
/// a sealed document (ADR 0832): a software key first — no PIN, no hardware — then the card, which may ask for the PIN. A cancelled PIN prompt is
/// an <see cref="OperationCanceledException"/>, as the Messenger's screens expect of a host's opener (ADR 0967).
/// </summary>
internal sealed class ConversationKeyOpener : IConversationKeyOpener
{
    /// <summary>Opens a Messages file envelope for range decryption (#2316), or null for the whole-file path.</summary>
    public Task<EnvelopeRangeReader?> OpenRangeAsync(IRandomAccessSource envelope, CancellationToken cancellationToken = default) =>
        EnvelopeOpener.OpenRangeAsync(envelope, EnvelopePayloadKind.Raw, cancellationToken);

    public async Task<byte[]> OpenAsync(byte[] wrappedKey, CancellationToken cancellationToken = default)
    {
        var recipients = EnvelopeRecipients.Of(wrappedKey);

        // Only the signed-in user's own keys, software or card, as for a sealed document (ADR 0969).
        var enrolled = await EnvelopeOpener.SignedIn(cancellationToken);
        if (enrolled.Keys is null)
        {
            throw new EnvelopeStaysSealedException("the keys enrolled for you could not be checked", SealedOutcome.Unknown);
        }

        bool Admitted(System.Security.Cryptography.X509Certificates.X509Certificate2 certificate) => SealedContent.Admits(certificate, enrolled);

        if (OpenWithSoftwareKey(wrappedKey, Admitted) is { } opened)
        {
            return opened;
        }

        if (await CardEnvelopeOpener.TryOpenRawAsync(wrappedKey, recipients, Admitted) is { } fromCard)
        {
            return fromCard;
        }

        // A cancelled PIN prompt is the user's decision, not a failure (ADR 0967): an OperationCanceledException, after
        // which the thread shows its messages sealed and asks again only when the user does (the Messenger's KeyPrompt).
        throw EnvelopeOpener.Refusal(recipients, enrolled);
    }

    // The user's ADMITTED store keys, tried against the envelope; null when none opens it. The recipient list is
    // ADVISORY here, never the verdict (Mobile #495 / core #2767, the #461 walk): a platform CMS decode listed ONE
    // recipient of an envelope sealed to three, so a pre-check "does any admitted key appear in the list" refused a
    // file that opens. The envelope's own bytes decide — Decrypt picks the recipient whose key the store holds, and a
    // store with no addressee among it fails exactly as before.
    private static byte[]? OpenWithSoftwareKey(
        byte[] cms, Func<System.Security.Cryptography.X509Certificates.X509Certificate2, bool> admitted)
    {
        var all = EnvelopeOpener.Keys();
        var keys = new System.Security.Cryptography.X509Certificates.X509Certificate2Collection(
            all.Cast<System.Security.Cryptography.X509Certificates.X509Certificate2>().Where(admitted).ToArray());
        if (keys.Count == 0)
        {
            return null;   // nothing enrolled here: the card may still hold the key
        }

        try
        {
            var envelope = new EnvelopedCms();
            envelope.Decode(cms);
            envelope.Decrypt(keys);
            return envelope.ContentInfo.Content;
        }
        catch (CryptographicException)
        {
            return null;   // addressed here but not openable with this store: the card may still hold the key
        }
    }
}
