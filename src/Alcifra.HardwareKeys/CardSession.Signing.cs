using System.Formats.Asn1;
using System.Security.Cryptography;
using CAManagement.Pkcs11;
using CAManagement.Pkcs11.DataStructures;
using CAManagement.Pkcs11.Extensions;
using Microsoft.Extensions.Logging;
using Alcifra.ApiClient;
using Alcifra.ApiClient.Offline;

namespace Alcifra.HardwareKeys;

// The signing half of the card session (ADR 1230): every signature opens a FRESH login — the PIN is asked and checked by
// the card each time, never inherited from the decryption session held for reading (which pinOncePerSession can cover).
public static partial class CardSession
{
    internal static async Task<byte[]> SignWithFreshPresenceAsync(
        Pkcs11Library library, string tokenSerial, string tokenLabel, string objectLabel, byte[]? keyId,
        OfflineSignatureAlgorithm algorithm, byte[] data, CancellationToken cancellationToken)
    {
        // Drop any held login so the card checks the PIN again for this signature (ADR 1230).
        if (Sessions.Remove(tokenSerial, out var held))
        {
            Close(held, loginAlreadyGone: false);
        }

        Declined.Remove(tokenSerial);

        foreach (var slot in library.GetSlotList(tokenPresent: true))
        {
            string serial;
            try
            {
                serial = library.GetTokenInfo(slot).SerialNumber.AsPkcs11String().Trim();
            }
            catch (Exception e) when (CardModule.IsUnrecognisedVirtualSlot(e))
            {
                ApiClientSettings.Logger.LogDebug(e, "Skipping a virtual slot the module does not recognise");
                continue;
            }
            catch (Exception e)
            {
                ApiClientSettings.Logger.LogWarning(e, "Reading a slot's token info while looking for a signing card failed");
                continue;
            }

            if (!string.Equals(serial, tokenSerial, StringComparison.Ordinal))
            {
                continue;
            }

            if (PinPrompt is null)
            {
                throw new OfflineSigningException("No PIN prompt is available for the signing card.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (await PinPrompt(new CardBeingUnlocked(tokenLabel, tokenSerial, objectLabel)) is not { Length: > 0 } pin)
            {
                throw new OfflineSigningException("The card PIN was not entered; nothing was signed.");
            }

            Pkcs11Session? session = null;
            LoginScope? login = null;
            try
            {
                session = library.OpenSession(slot, readWrite: false);
                login = session.Login(pin);
                var keys = session.FindObjects(CK_OBJECT_CLASS.CKO_PRIVATE_KEY);
                if (keys.Count == 0)
                {
                    throw new OfflineSigningException("The card shows no private key once the PIN was accepted.");
                }

                var key = keys[0];
                if (keyId is { Length: > 0 })
                {
                    var match = keys.ToList().FindIndex(handle =>
                    {
                        try
                        {
                            return session.GetAttributeValue(handle, CK_ATTRIBUTE_TYPE.CKA_ID).AsSpan().SequenceEqual(keyId);
                        }
                        catch (Exception)
                        {
                            return false;
                        }
                    });
                    if (match < 0)
                    {
                        throw new OfflineSigningException("The card shows no private key matching this certificate.");
                    }

                    key = keys[match];
                }

                return algorithm switch
                {
                    OfflineSignatureAlgorithm.EcdsaSha256 => RawEcdsaToDer(session.Sign(CK_MECHANISM_TYPE.CKM_ECDSA, SHA256.HashData(data), key)),
                    OfflineSignatureAlgorithm.EcdsaSha384 => RawEcdsaToDer(session.Sign(CK_MECHANISM_TYPE.CKM_ECDSA, SHA384.HashData(data), key)),
                    OfflineSignatureAlgorithm.RsaSha256 => session.Sign(CK_MECHANISM_TYPE.CKM_SHA256_RSA_PKCS, data, key),
                    _ => throw new OfflineSigningException($"The signature algorithm '{algorithm}' is not supported by a card."),
                };
            }
            catch (Exception e) when (PinFailureOf(e) is { } failure)
            {
                ApiClientSettings.Logger.LogWarning(e, "The card {Serial} rejected the PIN ({Failure}); nothing was signed.", tokenSerial, failure);
                throw new CardPinRejectedException(failure, tokenSerial, e);
            }
            catch (Pkcs11Exception e)
            {
                throw new OfflineSigningException($"The card {tokenSerial} refused the signature ({e.Message}).", e);
            }
            finally
            {
                try
                {
                    login?.Dispose();
                }
                catch (Exception e)
                {
                    ApiClientSettings.Logger.LogDebug(e, "Closing the signing login did not complete cleanly");
                }

                try
                {
                    session?.Dispose();
                }
                catch (Exception e)
                {
                    ApiClientSettings.Logger.LogDebug(e, "Closing the signing session did not complete cleanly");
                }
            }
        }

        throw new OfflineSigningException($"The card {tokenSerial} is not present, so nothing was signed.");
    }

    /// <summary>PKCS#11 returns ECDSA signatures as raw r||s; X.509/CMS and .NET verify DER SEQUENCE { r, s }.</summary>
    internal static byte[] RawEcdsaToDer(byte[] raw)
    {
        if (raw.Length == 0 || raw.Length % 2 != 0)
        {
            throw new OfflineSigningException($"The card returned a malformed ECDSA signature ({raw.Length} bytes).");
        }

        var half = raw.Length / 2;
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteIntegerUnsigned(TrimZeros(raw.AsSpan(0, half)));
            writer.WriteIntegerUnsigned(TrimZeros(raw.AsSpan(half)));
        }

        return writer.Encode();

        static ReadOnlySpan<byte> TrimZeros(ReadOnlySpan<byte> value)
        {
            var trimmed = value.TrimStart((byte)0);
            return trimmed.IsEmpty ? value[^1..] : trimmed;
        }
    }
}
