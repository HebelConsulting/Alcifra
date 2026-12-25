using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.Keys.Envelopes;

namespace Alcifra.ApiClient.Offline;

// Range decryption of a stored CMS envelope (#2316, option 1): the content key is unwrapped once (software key,
// composite key or card), then EnvelopeRangeReader decrypts only the ranges the player asks for. A stored bare CMS
// envelope reaches this path wherever it is served by ranges (presigned storage or the at-rest token door); the
// strict tier's S/MIME .p7m message stays whole-file.
public static partial class EnvelopeOpener
{
    private const string AesCbcOid = "2.16.840.1.101.3.4.1.42";

    /// <summary>
    /// Opens <paramref name="envelope"/> for range decryption with the signed-in user's admitted keys, or returns
    /// null when the stored bytes are not a range-readable envelope (the caller then opens it whole).
    /// </summary>
    /// <exception cref="ISealedRefusal">No admitted key opened the envelope (or a PIN was refused/cancelled).</exception>
    public static async Task<EnvelopeRangeReader?> OpenRangeAsync(
        IRandomAccessSource envelope, EnvelopePayloadKind kind, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        var prefixLength = (int)Math.Min(envelope.Length, EnvelopeHeader.PrefixBytes);
        if (prefixLength <= 0)
        {
            return null;
        }

        var prefix = await envelope.ReadAsync(0, prefixLength, cancellationToken).ConfigureAwait(false);
        if (EnvelopeHeader.TryParse(prefix, envelope.Length) is not { } header || header.CipherOid != AesCbcOid)
        {
            return null;
        }

        // The recipient SET is cut from the prefix by the range reader's own BER walk: the platform's reader cannot
        // walk a large indefinite-length envelope from its first 64 KiB, and the SET always sits inside the prefix.
        IReadOnlyList<(string Issuer, string Serial)> recipients =
            EnvelopeHeader.RecipientInfosOf(prefix, envelope.Length) is { } recipientSet
                ? EnvelopeRecipients.OfRecipientSet(recipientSet)
                : [];
        if (recipients.Count == 0)
        {
            return null;
        }

        var enrolled = await SignedIn(cancellationToken).ConfigureAwait(false);
        if (enrolled.Keys is null)
        {
            throw new EnvelopeStaysSealedException("the keys enrolled for you could not be checked", SealedOutcome.Unknown);
        }

        bool Admitted(X509Certificate2 certificate) => SealedContent.Admits(certificate, enrolled);
        var unsupported = false;

        try
        {
            // Software keys: the user's certificate store, addressed AND enrolled before its private key is touched.
            foreach (var certificate in EnvelopeRecipients.AddressedTo(recipients, Keys()).Where(Admitted))
            {
                CertificateEnvelopeKey key;
                try
                {
                    key = new CertificateEnvelopeKey(certificate);
                }
                catch (NotSupportedException e)
                {
                    // A key type this reader does not handle (an X25519 software key, say): open whole instead.
                    unsupported = true;
                    ApiClientSettings.Logger.LogDebug("Certificate {Subject} is not supported for range decryption: {Reason}", certificate.Subject, e.Message);
                    continue;
                }
                catch (CryptographicException e)
                {
                    ApiClientSettings.Logger.LogDebug("Skipping certificate {Subject} for range decryption: {Reason}", certificate.Subject, e.Message);
                    continue;
                }

                using (key)
                {
                    if (await ReaderWithKeyAsync(envelope, prefix, kind, key, cancellationToken).ConfigureAwait(false) is { } reader)
                    {
                        return reader;
                    }
                }
            }

            // Composite post-quantum software keys, before the card (no PIN).
            foreach (var key in CompositeKeys())
            {
                try
                {
                    var certificate = key.Certificate;
                    if (!EnvelopeRecipients.Matches(certificate, recipients) || !Admitted(certificate))
                    {
                        continue;
                    }

                    if (await ReaderWithKeyAsync(envelope, prefix, kind, key, cancellationToken).ConfigureAwait(false) is { } reader)
                    {
                        return reader;
                    }
                }
                catch (Exception e) when (e is EnvelopeException or CryptographicException or InvalidOperationException)
                {
                    ApiClientSettings.Logger.LogDebug("Composite key did not open the envelope for range decryption: {Reason}", e.Message);
                }
            }

            // The card last: it may ask for the PIN.
            if (CardOpenContentKey is { } cardOpen && await cardOpen(prefix, recipients, Admitted) is { } cardContent)
            {
                using (cardContent)
                {
                    return await CreateReaderAsync(envelope, prefix, kind, cardContent, cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (EnvelopeRangeUnsupportedException e)
        {
            ApiClientSettings.Logger.LogDebug("The envelope cannot be read by ranges ({Reason}); opening it whole.", e.Message);
            return null;
        }

        if (unsupported)
        {
            return null;
        }

        throw Refusal(recipients, enrolled);
    }

    // One key's attempt: a decline (EnvelopeException) returns null so the next key is tried; an unsupported layout
    // (EnvelopeRangeUnsupportedException) propagates so the caller falls back to opening the envelope whole.
    private static async Task<EnvelopeRangeReader?> ReaderWithKeyAsync(
        IRandomAccessSource envelope, byte[] prefix, EnvelopePayloadKind kind, IEnvelopeKey key, CancellationToken cancellationToken)
    {
        try
        {
            using var content = Alcifra.Keys.Envelopes.EnvelopeOpener.OpenContentKey(prefix, key);
            return await CreateReaderAsync(envelope, prefix, kind, content, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is EnvelopeException or CryptographicException)
        {
            ApiClientSettings.Logger.LogDebug("Key {Subject} did not open the envelope for range decryption: {Reason}", key.Certificate.Subject, e.Message);
            return null;
        }
    }

    private static Task<EnvelopeRangeReader> CreateReaderAsync(
        IRandomAccessSource envelope, byte[] prefix, EnvelopePayloadKind kind, EnvelopeContentKey content, CancellationToken cancellationToken) =>
        EnvelopeRangeReader.OpenAsync(envelope, content, kind, prefix, cancellationToken);
}
